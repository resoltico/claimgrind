namespace ClaimGrind.Server

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Xml.Linq
open Microsoft.AspNetCore.DataProtection.KeyManagement
open Microsoft.AspNetCore.DataProtection.XmlEncryption
open Microsoft.AspNetCore.DataProtection.Repositories
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open Microsoft.Extensions.Options
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.HostSecurity
open ClaimGrind.Application

/// Encrypts and opens key-ring elements under the installation data key, which only the writer holds.
[<Sealed>]
type internal KeyRingSeal(seal: byte array -> byte array, openSealed: byte array -> byte array) =
    static member ElementName = XName.Get "claimgrindKeyRing"
    static member Version = "1"

    member _.Encrypt(element: XElement) =
        let plain = Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting))

        try
            XElement(
                KeyRingSeal.ElementName,
                XAttribute(XName.Get "version", KeyRingSeal.Version),
                Convert.ToBase64String(seal plain)
            )
        finally
            CryptographicOperations.ZeroMemory plain

    member _.Decrypt(element: XElement) =
        match element.Attribute(XName.Get "version") with
        | NonNull version when
            element.Name = KeyRingSeal.ElementName && version.Value = KeyRingSeal.Version
            ->
            ()
        | _ ->
            raise (
                CryptographicException "The key-ring element is not sealed by this installation."
            )

        let plain = openSealed (Convert.FromBase64String element.Value)

        try
            XElement.Parse(Encoding.UTF8.GetString plain)
        finally
            CryptographicOperations.ZeroMemory plain

/// Data Protection creates the decryptor by type name with the service provider.
[<Sealed>]
type KeyRingDecryptor(services: IServiceProvider) =
    let keyRing = services.GetRequiredService<KeyRingSeal>()

    interface IXmlDecryptor with
        member _.Decrypt(encryptedElement) = keyRing.Decrypt encryptedElement

[<Sealed>]
type internal KeyRingEncryptor(keyRing: KeyRingSeal) =
    interface IXmlEncryptor with
        member _.Encrypt(plaintextElement) =
            EncryptedXmlInfo(keyRing.Encrypt plaintextElement, typeof<KeyRingDecryptor>)

module SessionKeys =
    /// Every stored key must be sealed by the installation; a plaintext key is refused, not used.
    [<Literal>]
    let internal applicationName = "ClaimGrind.Server"

    /// A stored element is admissible when it is a key sealed by the installation, or a revocation,
    /// which can only withdraw keys. Anything else, including a plaintext key, is not.
    let internal admissible (root: XElement) =
        let attribute name (element: XElement) =
            match element.Attribute(XName.Get name) with
            | NonNull value -> Some value.Value
            | Null -> None

        let decryptorName =
            match typeof<KeyRingDecryptor>.FullName with
            | NonNull name -> name + ","
            | Null -> invalidOp "The key-ring decryptor has a type name."

        let sealedSecret (secret: XElement) =
            attribute "decryptorType" secret
            |> Option.exists (fun name -> name.StartsWith(decryptorName, StringComparison.Ordinal))
            && secret.Elements()
               |> Seq.exists (fun child -> child.Name = KeyRingSeal.ElementName)

        // Data Protection writes its elements in its own XML namespace.
        let named name (element: XElement) = element.Name.LocalName = name

        match root.Name.LocalName with
        | "revocation" -> true
        | "key" ->
            let secrets =
                root.Descendants() |> Seq.filter (named "encryptedSecret") |> Seq.toList

            not secrets.IsEmpty
            && List.forall sealedSecret secrets
            && root.Descendants()
               |> Seq.filter (named "masterKey")
               |> Seq.forall (fun master ->
                   master.Ancestors() |> Seq.exists (named "encryptedSecret"))
        | _ -> false

    let internal sealedKey (bytes: byte array) =
        try
            // Load from bytes so the stored byte-order mark and declaration are honoured.
            use stream = new MemoryStream(bytes, false)

            match XDocument.Load(stream).Root with
            | Null -> false
            | NonNull root -> admissible root
        with :? Xml.XmlException ->
            false

    let admit (path: string) =
        let invalid () =
            WebStartupDiagnostics.refuse (
                WebStartupProblem.InvalidSetting WebSetting.KeyRingDirectory
            )

        if not (Path.IsPathFullyQualified path) || not (Directory.Exists path) then
            invalid ()

        try
            let mode = File.GetUnixFileMode(path: string)

            let writable =
                UnixFileMode.GroupRead
                ||| UnixFileMode.GroupWrite
                ||| UnixFileMode.GroupExecute
                ||| UnixFileMode.OtherRead
                ||| UnixFileMode.OtherWrite
                ||| UnixFileMode.OtherExecute

            let required =
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

            if mode &&& writable <> UnixFileMode.None || mode &&& required <> required then
                invalid ()

            for file in Directory.EnumerateFiles(path, "*.xml") do
                match PrivateFile.read 1048576 file with
                | Ok bytes ->
                    let protectedKey = sealedKey bytes
                    CryptographicOperations.ZeroMemory bytes

                    if not protectedKey then
                        WebStartupDiagnostics.refuse WebStartupProblem.KeyRingUnprotected
                | Error _ -> invalid ()

            DirectoryInfo path
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? PlatformNotSupportedException -> invalid ()

    /// Data Protection for the writer: its key ring is sealed by the installation, and a key that
    /// appears in the directory unsealed while the writer runs is ignored, never used.
    let internal protection
        (directory: DirectoryInfo)
        (keyRing: KeyRingSeal)
        (services: IServiceCollection)
        =
        let files =
            FileSystemXmlRepository(
                directory,
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            )

        let repository =
            { new IXmlRepository with
                member _.GetAllElements() =
                    let elements = files.GetAllElements() |> Seq.toArray
                    let kept = elements |> Array.filter admissible

                    if kept.Length <> elements.Length then
                        Console.Error.WriteLine(
                            Text.Json.JsonSerializer.Serialize
                                {|
                                    kind = "keyRingElementIgnored"
                                    count = elements.Length - kept.Length
                                |}
                        )

                    Array.AsReadOnly kept :> Collections.Generic.IReadOnlyCollection<XElement>

                member _.StoreElement(element, friendlyName) =
                    files.StoreElement(element, friendlyName)
            }

        services.AddDataProtection().SetApplicationName(applicationName) |> ignore
        services.AddSingleton keyRing |> ignore

        services.Configure<KeyManagementOptions>(fun (options: KeyManagementOptions) ->
            options.XmlRepository <- repository
            options.XmlEncryptor <- KeyRingEncryptor keyRing)
        |> ignore

    let internal configure
        (directory: DirectoryInfo)
        (keyRing: KeyRingSeal)
        issuer
        methods
        idle
        (sessions: ISessionStore)
        (providerSessionTag: string -> string)
        (services: IServiceCollection)
        =
        protection directory keyRing services


        services.AddSingleton<
            Microsoft.AspNetCore.Antiforgery.IAntiforgeryAdditionalDataProvider,
            BrowserAntiforgeryScope
         >()
        |> ignore

        services.AddSingleton<IPostConfigureOptions<CookieAuthenticationOptions>>(fun provider ->
            let protection = provider.GetRequiredService<IDataProtectionProvider>()
            let diagnose (code: string) = Console.Error.WriteLine code

            PostConfigureOptions<CookieAuthenticationOptions>(
                "Cookies",
                fun options ->
                    options.SessionStore <-
                        OidcTicketStore(
                            issuer,
                            methods,
                            idle,
                            options.ExpireTimeSpan,
                            sessions,
                            providerSessionTag,
                            protection,
                            diagnose
                        )
            )
            :> IPostConfigureOptions<CookieAuthenticationOptions>)
        |> ignore
