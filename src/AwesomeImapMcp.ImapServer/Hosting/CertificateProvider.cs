using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.ImapServer.Auth;
using Microsoft.Extensions.Logging;

namespace AwesomeImapMcp.ImapServer.Hosting;

/// <summary>
/// Supplies the server certificate: the configured PEM pair (reloaded when either file changes,
/// so a renewal needs no restart) or, when none is configured, a self-signed <c>localhost</c>
/// certificate for local testing. A reload that fails keeps the last good certificate and is
/// logged once per change, not once per connection.
/// <para>
/// With <paramref name="selfSignedDirectory"/> set, the self-signed pair is kept there as
/// <see cref="SelfSignedCertFileName"/> / <see cref="SelfSignedKeyFileName"/> (owner-only on Unix)
/// and reused across restarts, so a mail app trusts it once; it is regenerated when fewer than
/// 30 days of validity remain or the files cannot be loaded. Without it the pair lives in memory only.
/// </para>
/// </summary>
public sealed class CertificateProvider(ImapServerConfig config, ILogger<CertificateProvider> logger,
    string? selfSignedDirectory = null)
{
    public const string SelfSignedCertFileName = "imap-selfsigned-cert.pem";
    public const string SelfSignedKeyFileName = "imap-selfsigned-key.pem";

    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private readonly object _gate = new();
    private X509Certificate2? _current;
    private bool _attempted;
    private (DateTime CertWrite, long CertLength, DateTime KeyWrite, long KeyLength)? _loadedStamp;
    private string? _missingLogged;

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
            {
                if (_current is null || NeedsRenewal(_current))
                    _current = LoadOrCreateSelfSigned();
                return _current;
            }

            var missing = !File.Exists(config.CertPath) ? config.CertPath! : !File.Exists(config.KeyPath) ? config.KeyPath! : null;
            if (missing is not null)
            {
                if (_missingLogged != missing)
                {
                    _missingLogged = missing;
                    logger.LogError("IMAP server certificate file not found: {Path}{Kept}", missing,
                        _current is null ? "" : "; keeping the previous certificate");
                }
                _attempted = false;   // load again once the file is back
                return _current ?? throw new InvalidOperationException(
                    $"The configured IMAP server certificate could not be loaded: file not found: {missing}");
            }
            _missingLogged = null;

            var stamp = ReadStamp();
            if (_attempted && _loadedStamp == stamp)
            {
                // This exact state was already loaded, or already failed and was logged.
                return _current ?? throw new InvalidOperationException(
                    "The configured IMAP server certificate could not be loaded.");
            }

            _attempted = true;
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

    private static bool NeedsRenewal(X509Certificate2 cert) =>
        cert.NotAfter.ToUniversalTime() - DateTime.UtcNow < RenewBefore;

    /// <summary>The persisted self-signed pair when it is usable for 30 more days; otherwise a new, persisted one.</summary>
    private X509Certificate2 LoadOrCreateSelfSigned()
    {
        if (selfSignedDirectory is null) return CreateSelfSigned().Certificate;

        var certPath = Path.Combine(selfSignedDirectory, SelfSignedCertFileName);
        var keyPath = Path.Combine(selfSignedDirectory, SelfSignedKeyFileName);
        if (File.Exists(certPath) || File.Exists(keyPath))
        {
            try
            {
                var persisted = LoadPem(certPath, keyPath);
                if (!NeedsRenewal(persisted)) return persisted;
                logger.LogInformation("IMAP server: the self-signed certificate expires {NotAfter:u}; regenerating it",
                    persisted.NotAfter.ToUniversalTime());
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                logger.LogWarning(ex, "IMAP server: cannot load the saved self-signed certificate from {Directory}; regenerating it",
                    selfSignedDirectory);
            }
        }

        var (cert, certPem, keyPem) = CreateSelfSigned();
        try
        {
            // Key first: a reader that sees the new certificate then also finds its key.
            OwnerOnlyFile.WriteAllTextAtomic(keyPath, keyPem);
            OwnerOnlyFile.WriteAllTextAtomic(certPath, certPem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "IMAP server: cannot save the self-signed certificate in {Directory}; " +
                                  "a new one will be generated on the next start", selfSignedDirectory);
        }
        return cert;
    }

    private static (X509Certificate2 Certificate, string CertPem, string KeyPem) CreateSelfSigned()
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
        return (X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null),
            cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }
}
