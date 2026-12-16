using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Retail.Transport;

namespace Retail.Register;

/// <summary>A client identity for the separate HTTPS PIN-register endpoint.</summary>
public sealed class RegisterClientCertificate
{
    private readonly string _path;
    private readonly string _password;

    public RegisterClientCertificate(string path, string password)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(password))
            throw new InvalidDataException("Для сертификата кассы укажите абсолютный путь к PFX и пароль.");
        _path = path;
        _password = password;
    }

    internal HttpMessageHandler CreateHandler()
    {
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadPkcs12FromFile(_path, _password);
        }
        catch (Exception problem) when (problem is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Не удалось открыть PFX кассы. Проверьте файл, доступ и пароль.");
        }

        try
        {
            if (!certificate.HasPrivateKey || !TlsCertificateUsage.IsCurrentLeafFor(certificate, TlsCertificateUsage.ClientAuth))
                throw new InvalidDataException("Нужен действующий клиентский сертификат кассы с закрытым ключом.");
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
            // Do not install a server validation callback. Chain and host checks use the OS trust store.
            handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
            return new ClientCertificateHandler(certificate, handler);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    private sealed class ClientCertificateHandler(X509Certificate2 certificate, SocketsHttpHandler handler)
        : DelegatingHandler(handler)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) certificate.Dispose();
        }
    }
}
