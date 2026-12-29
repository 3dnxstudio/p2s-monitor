using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace P2SMonitor.Connection;

internal static class PrinterTls
{
    private static readonly Lazy<X509Certificate2Collection> Authorities = new(LoadAuthorities);

    public static SslClientAuthenticationOptions Options(string serial) => new()
    {
        // The printer's certificate names its serial, while its IP address may change.
        TargetHost = serial,
        EnabledSslProtocols = SslProtocols.Tls12,
        AllowTlsResume = false,
        CertificateChainPolicy = Policy(Authorities.Value)
    };

    private static X509ChainPolicy Policy(X509Certificate2Collection certificates)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        foreach (var certificate in certificates)
        {
            var target = certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
                ? policy.CustomTrustStore : policy.ExtraStore;
            target.Add(certificate);
        }
        return policy;
    }

    private static X509Certificate2Collection LoadAuthorities()
    {
        var assembly = typeof(PrinterTls).Assembly;
        var certificates = new X509Certificate2Collection();
        foreach (string resource in assembly.GetManifestResourceNames().Where(name => name.EndsWith(".pem", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            certificates.ImportFromPem(reader.ReadToEnd());
        }
        return certificates;
    }
}
