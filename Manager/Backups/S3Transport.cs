using System.Security.Cryptography.X509Certificates;
using Amazon.Runtime;

namespace Manager;

// Scope the private root to this S3 client. Platform TLS still verifies the host and chain.
internal sealed class S3Transport(string ca) : Amazon.Runtime.HttpClientFactory
{
    public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
    public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;

    public override HttpClient CreateHttpClient(IClientConfig clientConfig)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        if (ca != "")
        {
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
            policy.CustomTrustStore.ImportFromPem(ca);
            handler.SslOptions.CertificateChainPolicy = policy;
        }
        return new HttpClient(handler);
    }
}
