import java.io.FileInputStream;
import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.security.KeyStore;
import java.security.cert.Certificate;
import java.security.cert.CertificateFactory;
import java.time.Duration;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManagerFactory;

/**
 * The identity healthcheck's realm step: the ClaimGrind realm must answer discovery on the public
 * HTTPS listener, verified against the installation's own CA. Keycloak reports ready with an empty
 * database, so readiness alone cannot show that the one-shot realm import happened.
 *
 * <p>Arguments: the issuer URL and the CA certificate file. Exit 0 when discovery answers 200;
 * otherwise exit 1 with the cause on standard error.
 */
public final class RealmProbe {
    private RealmProbe() {}

    public static void main(String[] arguments) throws Exception {
        if (arguments.length != 2) {
            System.err.println("Usage: RealmProbe ISSUER CA_FILE");
            System.exit(2);
        }
        String issuer = arguments[0];
        KeyStore trust = KeyStore.getInstance(KeyStore.getDefaultType());
        trust.load(null, null);
        try (FileInputStream file = new FileInputStream(arguments[1])) {
            int index = 0;
            for (Certificate certificate : CertificateFactory.getInstance("X.509").generateCertificates(file)) {
                trust.setCertificateEntry("ca-" + index++, certificate);
            }
        }
        TrustManagerFactory trustManagers = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
        trustManagers.init(trust);
        SSLContext tls = SSLContext.getInstance("TLS");
        tls.init(null, trustManagers.getTrustManagers(), null);
        HttpClient client = HttpClient.newBuilder()
            .sslContext(tls)
            .connectTimeout(Duration.ofSeconds(2))
            .followRedirects(HttpClient.Redirect.NEVER)
            .build();
        HttpRequest request = HttpRequest.newBuilder(URI.create(issuer + "/.well-known/openid-configuration"))
            .timeout(Duration.ofSeconds(2))
            .GET()
            .build();
        int status;
        try {
            status = client.send(request, HttpResponse.BodyHandlers.discarding()).statusCode();
        } catch (java.io.IOException failure) {
            System.err.println("Realm discovery failed: " + failure);
            System.exit(1);
            return;
        }
        if (status == 200) {
            return;
        }
        if (status == 404) {
            System.err.println(
                "The identity database holds no claimgrind realm. The realm file is imported once and then deleted,"
                    + " so a configuration whose identity database was discarded cannot start again: configure a new"
                    + " directory or restore the identity database (docs/getting-started.md#stop-and-retain-data).");
        } else {
            System.err.println("Realm discovery answered HTTP " + status + ".");
        }
        System.exit(1);
    }
}
