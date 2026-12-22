namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open ClaimGrind.Server.Composition
open ClaimGrind.HostSecurity

[<NoEquality; NoComparison>]
type ServerCertificateBundle =
    {
        Leaf: X509Certificate2
        Chain: X509Certificate2Collection
    }

    member this.Dispose() =
        this.Leaf.Dispose()

        for certificate in this.Chain do
            certificate.Dispose()

module internal TlsCertificate =
    let private certificateBytes path =
        match PrivateFile.read (8 * 1024 * 1024) path with
        | Ok value when value.Length > 0 -> value
        | Ok _
        | Error _ -> WebStartupDiagnostics.refuse WebStartupProblem.CertificateAccessRefused

    let load hostname path =
        let bytes = certificateBytes path

        // macOS does not implement EphemeralKeySet for PKCS#12 imports. The certificate is a
        // private, mode-restricted local deployment input; use the platform default there and
        // retain ephemeral key storage everywhere it is supported.
        let keyStorage =
            if OperatingSystem.IsMacOS() then
                X509KeyStorageFlags.DefaultKeySet
            else
                X509KeyStorageFlags.EphemeralKeySet

        let loaded =
            try
                try
                    X509CertificateLoader.LoadPkcs12Collection(
                        ReadOnlySpan<byte>(bytes),
                        ReadOnlySpan<char>.Empty,
                        keyStorage
                    )
                with :? CryptographicException ->
                    WebStartupDiagnostics.refuse WebStartupProblem.CertificateInvalid
            finally
                CryptographicOperations.ZeroMemory(Span<byte>(bytes))

        try
            let leaf =
                match loaded |> Seq.filter _.HasPrivateKey |> Seq.toList with
                | [ certificate ] -> certificate
                | [] -> WebStartupDiagnostics.refuse WebStartupProblem.CertificateKeyMissing
                | _ -> WebStartupDiagnostics.refuse WebStartupProblem.CertificateInvalid

            let usable =
                try
                    let now = DateTime.UtcNow

                    let serverAuthentication =
                        leaf.Extensions
                        |> Seq.tryPick (function
                            | :? X509EnhancedKeyUsageExtension as value -> Some value
                            | _ -> None)
                        |> Option.exists (fun value ->
                            value.EnhancedKeyUsages
                            |> Seq.cast<Oid>
                            |> Seq.exists (fun usage -> usage.Value = "1.3.6.1.5.5.7.3.1"))

                    let authority =
                        leaf.Extensions
                        |> Seq.exists (function
                            | :? X509BasicConstraintsExtension as value ->
                                value.CertificateAuthority
                            | _ -> false)

                    leaf.NotBefore.ToUniversalTime() <= now
                    && now < leaf.NotAfter.ToUniversalTime()
                    && leaf.MatchesHostname(hostname, true, false)
                    && serverAuthentication
                    && not authority
                with :? CryptographicException ->
                    false

            if not usable then
                WebStartupDiagnostics.refuse WebStartupProblem.CertificateInvalid

            let chain = X509Certificate2Collection()

            for certificate in loaded do
                if not (Object.ReferenceEquals(certificate, leaf)) then
                    chain.Add certificate |> ignore

            { Leaf = leaf; Chain = chain }
        with _ ->
            for certificate in loaded do
                certificate.Dispose()

            reraise ()

/// The front's TLS and HTTP protocols. TLS 1.2 stays because .NET on macOS, a supported CLI
/// platform, negotiates TLS 1.3 only through Network.framework, whose SslStream aborts the
/// process when a peer drops the connection (.NET 11.0.1). On Linux, the shipped server platform,
/// every suite is forward-secret AEAD; other systems cannot restrict suites.
module internal FrontProtocols =
    let tls =
        Security.Authentication.SslProtocols.Tls12
        ||| Security.Authentication.SslProtocols.Tls13

    let suites =
        [
            Net.Security.TlsCipherSuite.TLS_AES_256_GCM_SHA384
            Net.Security.TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256
            Net.Security.TlsCipherSuite.TLS_AES_128_GCM_SHA256
            Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
            Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384
            Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256
            Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256
            Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
            Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256
        ]

    /// The suite policy for this system, where it can carry one.
    let policy linux =
        if linux then
            Some(Net.Security.CipherSuitesPolicy suites)
        else
            None

    let http = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2

    /// The only TLS server name the front answers: the origin's host name. Clients send no
    /// server name for an IP address, so an origin at an IP address admits none.
    let serverNameKnown (origin: Uri) (name: string | null) =
        match origin.HostNameType, name with
        | (UriHostNameType.IPv4 | UriHostNameType.IPv6), (null | "") -> true
        | (UriHostNameType.IPv4 | UriHostNameType.IPv6), _ -> false
        | _, null -> false
        | _, name -> String.Equals(name, origin.IdnHost, StringComparison.OrdinalIgnoreCase)

    /// The front's TLS settings, chosen per ClientHello: a connection that asks for another server
    /// name fails its handshake. Renegotiation is refused.
    let handshake (origin: Uri) (certificate: ServerCertificateBundle) linux =
        let context =
            Net.Security.SslStreamCertificateContext.Create(certificate.Leaf, certificate.Chain)

        let policy = policy linux

        Microsoft.AspNetCore.Server.Kestrel.Https.TlsHandshakeCallbackOptions(
            OnConnection =
                fun connection ->
                    if not (serverNameKnown origin connection.ClientHelloInfo.ServerName) then
                        raise (
                            Security.Authentication.AuthenticationException
                                "TLS server name refused."
                        )

                    let options =
                        Net.Security.SslServerAuthenticationOptions(
                            ServerCertificateContext = context,
                            EnabledSslProtocols = tls,
                            AllowRenegotiation = false,
                            // The protocols of `http`, as Kestrel offers them.
                            ApplicationProtocols =
                                Collections.Generic.List
                                    [
                                        Net.Security.SslApplicationProtocol.Http2
                                        Net.Security.SslApplicationProtocol.Http11
                                    ],
                            ClientCertificateRequired = false
                        )

                    policy |> Option.iter (fun policy -> options.CipherSuitesPolicy <- policy)
                    Threading.Tasks.ValueTask<_>(options)
        )
