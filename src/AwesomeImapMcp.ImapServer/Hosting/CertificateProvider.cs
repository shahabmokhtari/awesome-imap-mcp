using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeImapMcp.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace AwesomeImapMcp.ImapServer.Hosting;

/// <summary>
/// Supplies the server certificate: the configured PEM pair (reloaded when either file changes,
/// so a renewal needs no restart) or, when none is configured, an in-memory self-signed
/// <c>localhost</c> certificate for local testing. A reload that fails keeps the last good
/// certificate and is logged once per change, not once per connection.
/// </summary>
public sealed class CertificateProvider(ImapServerConfig config, ILogger<CertificateProvider> logger)
{
    private readonly object _gate = new();
    private X509Certificate2? _current;
    private (DateTime CertWrite, long CertLength, DateTime KeyWrite, long KeyLength)? _loadedStamp;

    /// <summary>True when both <c>cert_path</c> and <c>key_path</c> are set.</summary>
    public bool HasConfiguredCertificate =>
        !string.IsNullOrWhiteSpace(config.CertPath) && !string.IsNullOrWhiteSpace(config.KeyPath);

    /// <summary>
    /// The certificate to present. Throws <see cref="InvalidOperationException"/> only when no
    /// usable certificate has ever been loaded.
    /// </summary>
    public X509Certificate2 GetCurrent()
    {
        lock (_gate)
        {
            if (!HasConfiguredCertificate)
                return _current ??= CreateSelfSigned();

            var stamp = ReadStamp();
            if (_loadedStamp == stamp && _current is not null)
                return _current;
            if (_loadedStamp == stamp)   // this exact state already failed and was logged
                throw new InvalidOperationException("The configured IMAP server certificate could not be loaded.");

            _loadedStamp = stamp;
            try
            {
                var loaded = LoadPem(config.CertPath!, config.KeyPath!);
                // The previous certificate is not disposed: a handshake may still be using it.
                _current = loaded;
                return loaded;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                logger.LogError(ex,
                    "Cannot load the IMAP server certificate from imap_server.cert_path/key_path{Kept}",
                    _current is null ? "" : "; keeping the previous certificate");
                return _current ?? throw new InvalidOperationException(
                    "The configured IMAP server certificate could not be loaded.", ex);
            }
        }
    }

    private (DateTime, long, DateTime, long)? ReadStamp()
    {
        try
        {
            var cert = new FileInfo(config.CertPath!);
            var key = new FileInfo(config.KeyPath!);
            if (!cert.Exists || !key.Exists) return null;
            return (cert.LastWriteTimeUtc, cert.Length, key.LastWriteTimeUtc, key.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static X509Certificate2 LoadPem(string certPath, string keyPath)
    {
        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        // Round-trip through PKCS#12 so the private key is usable by SslStream on every platform.
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pfx), null);
    }

    private X509Certificate2 CreateSelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
