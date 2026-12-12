using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.ImapServer.Hosting;

namespace AwesomeImapMcp.ImapServer.Tests;

public sealed class CertificateProviderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cert_test_").FullName;
    private readonly (string Cert, string Key) _pem1, _pem2;
    private CapturingLogger<CertificateProvider> Logger { get; } = new();

    private string CertPath => Path.Combine(_dir, "server.crt");
    private string KeyPath => Path.Combine(_dir, "server.key");

    public CertificateProviderTests()
    {
        _pem1 = MakePem("one.example.test");
        _pem2 = MakePem("two.example.test");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static (string Cert, string Key) MakePem(string host)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    private void Overwrite((string Cert, string Key) pem)
    {
        File.WriteAllText(CertPath, pem.Cert);
        File.WriteAllText(KeyPath, pem.Key);
    }

    private CertificateProvider New((string Cert, string Key)? pem)
    {
        var cfg = new ImapServerConfig();
        if (pem is not null)
        {
            Overwrite(pem.Value);
            cfg.CertPath = CertPath;
            cfg.KeyPath = KeyPath;
        }
        return new CertificateProvider(cfg, Logger);
    }

    [Fact] public void LoadsConfiguredPem() => Assert.Equal("CN=one.example.test", New(_pem1).GetCurrent().Subject);

    [Fact] public void ConfiguredPem_HasUsablePrivateKey() => Assert.True(New(_pem1).GetCurrent().HasPrivateKey);

    [Fact] public void ReloadsWhenFilesChange()
    {
        var p = New(_pem1); p.GetCurrent(); Overwrite(_pem2);
        Assert.Equal("CN=two.example.test", p.GetCurrent().Subject);
    }

    [Fact] public void GarbageDuringRenewal_KeepsLastGoodCertificate()
    {
        var p = New(_pem1); p.GetCurrent(); File.WriteAllText(CertPath, "not a certificate");
        Assert.Equal("CN=one.example.test", p.GetCurrent().Subject);
        Assert.Single(Logger.Errors);
        p.GetCurrent();
        Assert.Single(Logger.Errors);      // logged once per change, not per connection
    }

    [Fact] public void RecoversAfterGarbageIsReplacedByValidPair()
    {
        var p = New(_pem1); p.GetCurrent(); File.WriteAllText(CertPath, "not a certificate");
        p.GetCurrent(); Overwrite(_pem2);
        Assert.Equal("CN=two.example.test", p.GetCurrent().Subject);
    }

    [Fact] public void GarbageAtFirstLoad_Throws()
    {
        var p = New(_pem1); File.WriteAllText(KeyPath, "garbage");
        Assert.Throws<InvalidOperationException>(() => p.GetCurrent());
        Assert.Single(Logger.Errors);
    }

    [Fact] public void NoPaths_GivesSelfSignedLocalhost()
    {
        var p = New(null);
        Assert.False(p.HasConfiguredCertificate);
        var cert = p.GetCurrent();
        Assert.Contains("localhost", cert.Subject);
        Assert.True(cert.HasPrivateKey);
        Assert.Same(cert, p.GetCurrent());
        var sans = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains("localhost", sans.EnumerateDnsNames());
        Assert.Contains(System.Net.IPAddress.Loopback, sans.EnumerateIPAddresses());
        Assert.Contains(System.Net.IPAddress.IPv6Loopback, sans.EnumerateIPAddresses());
        Assert.InRange((cert.NotAfter - cert.NotBefore).TotalDays, 364, 366);
    }

    [Fact] public void OnlyOnePathSet_IsNotConfigured()
    {
        var p = new CertificateProvider(new ImapServerConfig { CertPath = CertPath }, Logger);
        Assert.False(p.HasConfiguredCertificate);
    }

    // --- Missing configured files ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingConfiguredFileAtFirstLoad_ThrowsNamingThePath_AndLogs(bool certMissing)
    {
        var p = New(_pem1);
        var missing = certMissing ? CertPath : KeyPath;
        File.Delete(missing);
        var ex = Assert.Throws<InvalidOperationException>(() => p.GetCurrent());
        Assert.Contains(missing, ex.Message);
        Assert.Contains(missing, Assert.Single(Logger.Errors));
        Assert.Throws<InvalidOperationException>(() => p.GetCurrent());
        Assert.Single(Logger.Errors);      // logged once per state, not per connection
    }

    [Fact] public void MissingConfiguredFileAfterALoad_KeepsTheLastGoodCertificate()
    {
        var p = New(_pem1); p.GetCurrent();
        File.Delete(KeyPath);
        Assert.Equal("CN=one.example.test", p.GetCurrent().Subject);
        Assert.Contains(KeyPath, Assert.Single(Logger.Errors));
    }

    // --- Persisted self-signed certificate ---

    private string SelfSignedDir => Path.Combine(_dir, "data");
    private string PersistedCert => Path.Combine(SelfSignedDir, CertificateProvider.SelfSignedCertFileName);
    private string PersistedKey => Path.Combine(SelfSignedDir, CertificateProvider.SelfSignedKeyFileName);
    private CertificateProvider NewSelfSigned() => new(new ImapServerConfig(), Logger, SelfSignedDir);

    [Fact] public void SelfSigned_IsPersisted_AndReusedByTheNextProvider()
    {
        var first = NewSelfSigned().GetCurrent();
        Assert.True(File.Exists(PersistedCert));
        Assert.True(File.Exists(PersistedKey));
        var second = NewSelfSigned().GetCurrent();
        Assert.Equal(first.Thumbprint, second.Thumbprint);
        Assert.True(second.HasPrivateKey);
        Assert.Contains("localhost", second.Subject);
    }

    [Fact] public void SelfSigned_FilesAreOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;   // POSIX permissions only
        NewSelfSigned().GetCurrent();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PersistedKey));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PersistedCert));
    }

    [Fact] public void SelfSigned_NearExpiry_IsReplaced()
    {
        Directory.CreateDirectory(SelfSignedDir);
        string oldThumbprint;
        using (var rsa = RSA.Create(2048))
        {
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-300), DateTimeOffset.UtcNow.AddDays(10));
            oldThumbprint = cert.Thumbprint;
            File.WriteAllText(PersistedCert, cert.ExportCertificatePem());
            File.WriteAllText(PersistedKey, rsa.ExportPkcs8PrivateKeyPem());
        }

        var fresh = NewSelfSigned().GetCurrent();
        Assert.NotEqual(oldThumbprint, fresh.Thumbprint);
        Assert.True(fresh.NotAfter > DateTime.Now.AddDays(300));
        Assert.Equal(fresh.Thumbprint, NewSelfSigned().GetCurrent().Thumbprint);   // the replacement was persisted
    }

    [Fact] public void SelfSigned_GarbagePersistedFile_IsReplaced_WithAWarning()
    {
        var original = NewSelfSigned().GetCurrent();
        File.WriteAllText(PersistedCert, "not a certificate");

        var fresh = NewSelfSigned().GetCurrent();
        Assert.NotEqual(original.Thumbprint, fresh.Thumbprint);
        Assert.Contains(Logger.Messages, m => m.Contains("regenerating"));
        Assert.Empty(Logger.Errors);
        Assert.Equal(fresh.Thumbprint, NewSelfSigned().GetCurrent().Thumbprint);
    }
}
