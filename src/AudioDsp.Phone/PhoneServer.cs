using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;
using Microsoft.Extensions.DependencyInjection;
using QRCoder;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AudioDsp.Phone;

public sealed record NetworkAddress(IPAddress Address, string Name);

public sealed partial class PhoneSession : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly X509Certificate2 certificate;
    private readonly TimeProvider clock;
    private readonly long createdAt;
    private readonly string pairingToken = NewKey();
    private readonly CancellationTokenSource ended = new();
    private Task lifetime = Task.CompletedTask;
    private string authority = "";
    public string Address => $"https://{authority}/";
    public string PairingLink => $"{Address}#{pairingToken}";
    public string PairingCode { get; } = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    public string Fingerprint => certificate.GetCertHashString(HashAlgorithmName.SHA256);
    public bool TemporaryCertificate { get; }
    public byte[] CreateQrPng() => PngByteQRCodeHelper.GetQRCode(PairingLink, QRCodeGenerator.ECCLevel.M, 8, true);

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        return address.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..];
    }

    public static NetworkAddress[] Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
            adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or
                NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
        .Select(adapter => (adapter.Name, Info: adapter.GetIPProperties()))
        .OrderByDescending(adapter => adapter.Info.GatewayAddresses.Any(gateway => IsPrivate(gateway.Address)))
        .SelectMany(adapter => adapter.Info.UnicastAddresses.Where(unicast => IsPrivate(unicast.Address))
            .Select(unicast => new NetworkAddress(unicast.Address, $"{unicast.Address}   ·   {adapter.Name}")))
        .DistinctBy(item => item.Address).ToArray();

    public static Task<PhoneSession> StartAsync(IPAddress address, CancellationToken token = default) =>
        StartAsync(address, TimeProvider.System, token);

    internal static async Task<PhoneSession> StartAsync(IPAddress address, TimeProvider clock, CancellationToken token)
    {
        if (!IsPrivate(address) && !address.Equals(IPAddress.Loopback))
            throw new ArgumentException("请使用局域网 IPv4 地址。");
        token.ThrowIfCancellationRequested();
        var thumbprint = Environment.GetEnvironmentVariable("AUDIODSP_PHONE_CERT");
        bool temporary = string.IsNullOrWhiteSpace(thumbprint);
        var cert = temporary ? CreateCertificate(address) : FindCertificate(address, thumbprint!);
        PhoneSession? session = null;
        try
        {
            session = new PhoneSession(address, cert, temporary, clock);
            await session.app.StartAsync(token).ConfigureAwait(false);
            session.authority = new Uri(session.app.Urls.Single()).Authority;
            session.lifetime = session.MonitorAsync();
            return session;
        }
        catch
        {
            if (session != null) await session.DisposeAsync().ConfigureAwait(false);
            else cert.Dispose();
            throw;
        }
    }

    private PhoneSession(IPAddress address, X509Certificate2 cert, bool temporary, TimeProvider clock)
    {
        this.clock = clock;
        createdAt = clock.GetTimestamp();
        certificate = cert;
        TemporaryCertificate = temporary;
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddRoutingCore();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 12;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(12);
            options.Limits.MaxRequestBodySize = 16 * 96000 * sizeof(float);
            options.Listen(address, 0, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                listener.UseHttps(cert);
            });
        });
        app = builder.Build();
        app.Run(HandleAsync);
    }

    private static X509Certificate2 CreateCertificate(IPAddress address)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=AudioDSP", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(365));
        var bytes = cert.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(bytes, null); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static X509Certificate2 FindCertificate(IPAddress address, string thumbprint)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var matches = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint.Trim(), false);
        var now = DateTime.Now;
        return matches.SingleOrDefault(cert => cert.HasPrivateKey && cert.NotBefore <= now && cert.NotAfter > now &&
            cert.MatchesHostname(address.ToString(), false, false)) ??
            throw new InvalidOperationException("AUDIODSP_PHONE_CERT 指定的证书不存在、已过期、缺少私钥或不匹配所选 IP。");
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var remote = context.Connection.RemoteIpAddress;
        if (ended.IsCancellationRequested || remote == null || (!IsPrivate(remote) && !IPAddress.IsLoopback(remote)) ||
            !string.Equals(request.Host.Value, authority, StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 403;
            return;
        }
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "same-origin";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Permissions-Policy"] = "microphone=(self), camera=(), geolocation=()";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; worker-src 'self'; " +
            "connect-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        if (HttpMethods.IsGet(request.Method))
        {
            string? resource = request.Path.Value switch
            {
                "/" => "index.html",
                "/phone.js" => "phone.js",
                "/capture.js" => "capture.js",
                _ => null
            };
            using var stream = resource == null ? null : typeof(PhoneSession).Assembly.GetManifestResourceStream($"Phone.{resource}");
            if (stream == null) { response.StatusCode = 404; return; }
            response.ContentType = resource == "index.html" ? "text/html; charset=utf-8" : "text/javascript; charset=utf-8";
            await stream.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
            return;
        }
        if (!HttpMethods.IsPost(request.Method) || !string.Equals(request.Headers.Origin, $"https://{authority}",
            StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 403;
            return;
        }
        try
        {
            object reply = request.Path.Value switch
            {
                "/audio" => await ReadAudioAsync(request, context.RequestAborted).ConfigureAwait(false),
                "/live" => await ReadLiveAsync(request, context.RequestAborted).ConfigureAwait(false),
                _ => Command(request)
            };
            await response.WriteAsJsonAsync(reply, context.RequestAborted).ConfigureAwait(false);
        }
        catch (BadHttpRequestException error) when (!response.HasStarted) { response.StatusCode = error.StatusCode; }
        catch (OperationCanceledException) when (!response.HasStarted) { response.StatusCode = 408; }
    }

    private async Task MonitorAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(ended.Token).ConfigureAwait(false))
            {
                if (!Expired()) continue;
                ended.Cancel();
                break;
            }
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested) { }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await app.StopAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) Disconnect();
        ended.Cancel();
        try
        {
            await lifetime.ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            certificate.Dispose();
            ended.Dispose();
        }
    }
}
