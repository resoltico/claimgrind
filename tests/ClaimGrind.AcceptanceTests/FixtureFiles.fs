module internal ClaimGrind.AcceptanceTests.FixtureFiles

open System
open System.IO
open System.Diagnostics
open System.Globalization
open System.Text
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates

let directory () =
    let temporary = Path.GetTempPath()

    let physical =
        if
            OperatingSystem.IsMacOS()
            && temporary.StartsWith("/var/", StringComparison.Ordinal)
        then
            "/private" + temporary
        else
            temporary

    let path =
        Path.Combine(physical, "claimgrind-acceptance-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory(
        path,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )
    |> ignore

    path

let write directory name (bytes: byte array) =
    let path = Path.Combine(directory, name)
    File.WriteAllBytes(path, bytes)
    File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
    path

let text directory name (value: string) =
    write directory name (Text.Encoding.UTF8.GetBytes value)

let private ephemeralRanges =
    lazy
        let text, expected =
            if OperatingSystem.IsLinux() then
                File.ReadAllText "/proc/sys/net/ipv4/ip_local_port_range", 2
            elif OperatingSystem.IsMacOS() then
                let start =
                    ProcessStartInfo(
                        "/usr/sbin/sysctl",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                for argument in
                    [
                        "-n"
                        "net.inet.ip.portrange.first"
                        "net.inet.ip.portrange.last"
                        "net.inet.ip.portrange.hifirst"
                        "net.inet.ip.portrange.hilast"
                    ] do
                    start.ArgumentList.Add argument

                let result = ClaimGrind.TestSupport.BoundedProcess.run start None 1024 5000

                if result.ExitCode <> 0 then
                    invalidOp "Cannot read acceptance host ephemeral port ranges."

                Encoding.UTF8.GetString result.StandardOutput, 4
            else
                invalidOp "Acceptance fixture ports require Linux or macOS."

        let values =
            text.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun value -> Int32.Parse(value, CultureInfo.InvariantCulture))

        if values.Length <> expected then
            invalidOp "Unexpected acceptance host ephemeral port ranges."

        values
        |> Array.chunkBySize 2
        |> Array.map (fun pair ->
            let first, last = pair[0], pair[1]

            if first < 1 || last > 65535 || first > last then
                invalidOp "Invalid acceptance host ephemeral port range."

            first, last)

let private portBounds =
    match Environment.GetEnvironmentVariable "CLAIMGRIND_ACCEPTANCE_PORT_RANGE" with
    | null -> 10000, 32767
    | raw ->
        let invalid () =
            invalidOp "CLAIMGRIND_ACCEPTANCE_PORT_RANGE must be FIRST-LAST within 10000-32767."

        match raw.Split('-') with
        | [| first; last |] ->
            match
                Int32.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture),
                Int32.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture)
            with
            | (true, first), (true, last) when first >= 10000 && last <= 32767 && first <= last ->
                first, last
            | _ -> invalid ()
        | _ -> invalid ()

// The public origin and subprocess listener must be known before either can bind.
// Keep the advisory lock through listener teardown and across restarts. Keep the lock
// files in place: unlinking one would let another process lock a different inode.
let private portLocks =
    lazy
        let path =
            Path.Combine("/tmp", "claimgrind-acceptance-ports-" + Environment.UserName)

        Directory.CreateDirectory(
            path,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )
        |> ignore

        path

type Port internal (number: int, reservation: FileStream) =
    member _.Number = number
    member _.Https = "https://localhost:" + number.ToString(CultureInfo.InvariantCulture)
    member _.Http = "http://localhost:" + number.ToString(CultureInfo.InvariantCulture)

    interface IDisposable with
        member _.Dispose() = reservation.Dispose()

let private reserve (candidate: int) =
    let path =
        Path.Combine(portLocks.Value, candidate.ToString("D", CultureInfo.InvariantCulture))

    let reservation =
        try
            Some(
                new FileStream(
                    path,
                    FileStreamOptions(
                        Mode = FileMode.OpenOrCreate,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.None,
                        UnixCreateMode = Nullable(UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                    )
                )
            )
        with :? IOException as error when error.HResult = 11 || error.HResult = 35 ->
            // EAGAIN/EWOULDBLOCK on Linux and macOS respectively.
            None

    reservation
    |> Option.bind (fun lease ->
        try
            use listener = new TcpListener(IPAddress.Loopback, candidate)
            listener.ExclusiveAddressUse <- true
            listener.Start()
            Some(new Port(candidate, lease))
        with
        | :? SocketException as error when error.SocketErrorCode = SocketError.AddressAlreadyInUse ->
            lease.Dispose()
            None
        | error ->
            lease.Dispose()
            raise error)

let port () =
    let first, last = portBounds

    seq { first..last }
    |> Seq.filter (fun candidate ->
        // Chromium blocks Amanda port 10080.
        candidate <> 10080
        && (ephemeralRanges.Value
            |> Array.forall (fun (start, finish) -> candidate < start || candidate > finish)))
    |> Seq.tryPick reserve
    |> Option.defaultWith (fun () ->
        invalidOp
            $"No acceptance service port is available in {first}-{last} outside the ephemeral ranges.")

let certificate () =
    use key = RSA.Create(2048)

    let request =
        // Distinguish the issuer from its localhost leaves for OpenSSL chain construction.
        CertificateRequest(
            "CN=ClaimGrind synthetic service root",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        )

    request.CertificateExtensions.Add(X509BasicConstraintsExtension(true, false, 0, true))

    request.CertificateExtensions.Add(
        X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign ||| X509KeyUsageFlags.DigitalSignature,
            true
        )
    )

    let usages = OidCollection()
    usages.Add(Oid "1.3.6.1.5.5.7.3.1") |> ignore
    request.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(usages, true))
    let names = SubjectAlternativeNameBuilder()
    names.AddDnsName "localhost"
    request.CertificateExtensions.Add(names.Build())
    request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1.), DateTimeOffset.UtcNow.AddDays(1.))

let intermediateCertificate (issuer: X509Certificate2) =
    use key = RSA.Create(2048)

    let request =
        CertificateRequest(
            "CN=ClaimGrind synthetic service intermediate",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        )

    request.CertificateExtensions.Add(X509BasicConstraintsExtension(true, true, 0, true))
    request.CertificateExtensions.Add(X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true))

    use publicCertificate =
        request.Create(
            issuer,
            DateTimeOffset.UtcNow.AddMinutes(-5.),
            DateTimeOffset.UtcNow.AddHours(18.),
            RandomNumberGenerator.GetBytes 16
        )

    publicCertificate.CopyWithPrivateKey key

/// A replacement leaf preserves the owned trust anchor and localhost identity.
let serverCertificate (issuer: X509Certificate2) =
    use key = RSA.Create(2048)

    let request =
        CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)

    request.CertificateExtensions.Add(X509BasicConstraintsExtension(false, false, 0, true))

    request.CertificateExtensions.Add(
        X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true)
    )

    let usages = OidCollection()
    usages.Add(Oid "1.3.6.1.5.5.7.3.1") |> ignore
    request.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(usages, true))
    let names = SubjectAlternativeNameBuilder()
    names.AddDnsName "localhost"
    request.CertificateExtensions.Add(names.Build())

    use publicCertificate =
        request.Create(
            issuer,
            DateTimeOffset.UtcNow.AddMinutes(-1.),
            DateTimeOffset.UtcNow.AddHours(12.),
            RandomNumberGenerator.GetBytes 16
        )

    publicCertificate.CopyWithPrivateKey key
