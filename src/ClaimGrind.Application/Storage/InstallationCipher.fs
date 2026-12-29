namespace ClaimGrind.Application

open System
open System.Security.Cryptography

/// A wrapping key admitted from a private file at a host boundary.
[<Sealed>]
type MasterKey internal (bytes: byte array) =
    member internal _.Bytes = bytes

    interface IDisposable with
        member _.Dispose() =
            CryptographicOperations.ZeroMemory bytes

module MasterKey =
    [<Literal>]
    let Size = 32

    let admit (bytes: byte array) =
        if bytes.Length = Size then
            Some(new MasterKey(Array.copy bytes))
        else
            None

namespace ClaimGrind.Application.Storage

open System
open System.Globalization
open System.Security.Cryptography
open System.Text
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

[<NoEquality; NoComparison>]
type internal AttachmentWritePayload =
    {
        Verified: VerifiedAttachment
        PreviewCandidate: bool
        KeyedDigest: byte array
    }

module private CipherEnvelope =
    let ivBytes = 12
    let tagBytes = 16
    let overhead = ivBytes + tagBytes

    let sealWith (aes: AesGcm) (aad: byte array) (plain: ReadOnlySpan<byte>) =
        let envelope = Array.zeroCreate<byte>(plain.Length + overhead)
        RandomNumberGenerator.Fill(envelope.AsSpan(0, ivBytes))

        aes.Encrypt(
            ReadOnlySpan<byte>(envelope, 0, ivBytes),
            plain,
            envelope.AsSpan(ivBytes, plain.Length),
            envelope.AsSpan(ivBytes + plain.Length, tagBytes),
            ReadOnlySpan<byte> aad
        )

        envelope

    let seal (key: byte array) (aad: byte array) (plain: ReadOnlySpan<byte>) =
        use aes = new AesGcm(key, tagBytes)
        sealWith aes aad plain

    let openWith (aes: AesGcm) (aad: byte array) (envelope: byte array) =
        if envelope.Length < overhead then
            raise (CryptographicException "Invalid data envelope size.")

        let length = envelope.Length - overhead
        let plain = Array.zeroCreate<byte> length

        aes.Decrypt(
            ReadOnlySpan<byte>(envelope, 0, ivBytes),
            ReadOnlySpan<byte>(envelope, ivBytes, length),
            ReadOnlySpan<byte>(envelope, ivBytes + length, tagBytes),
            plain.AsSpan(),
            ReadOnlySpan<byte> aad
        )

        plain

    let openEnvelope (key: byte array) (aad: byte array) (envelope: byte array) =
        use aes = new AesGcm(key, tagBytes)
        openWith aes aad envelope

    // All authenticated fields are invariant numbers, GUIDs, and fixed structural tokens.
    let associatedData label (installationId: Guid) fields =
        String.concat "\u001f" ("claimgrind" :: label :: installationId.ToString("D") :: fields)
        |> Encoding.UTF8.GetBytes

    /// The wrapped data key authenticates the pinned ledger key: replacing the pin without the
    /// master key makes the installation's data key fail to open.
    let dataKeyBinding installationId (ledger: LedgerVerifier) =
        associatedData
            "data-key"
            installationId
            [ Convert.ToHexString(ledger.PublicKey: byte array) ]

/// Search tokens from one keyed hash state, reused for every piece so the key is set up once.
/// An instance is not thread-safe: each thread or call takes its own and disposes it.
[<Sealed>]
type internal SearchTokens(key: byte array) =
    let mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key)
    let digest = Array.zeroCreate<byte> 32

    /// The first 128 bits of HMAC-SHA256 over the piece's UTF-8 bytes.
    member _.Token(piece: ReadOnlySpan<byte>) =
        mac.AppendData piece
        let mutable written = 0

        if not (mac.TryGetHashAndReset(Span<byte> digest, &written)) then
            invalidOp "The search token digest did not fit."

        Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(ReadOnlySpan<byte>(digest, 0, 16))

    interface IDisposable with
        member _.Dispose() =
            mac.Dispose()
            CryptographicOperations.ZeroMemory(Span<byte> digest)

/// Independent HKDF keys bind ciphertext to a purpose and an admitted generation.
[<Sealed>]
type internal InstallationCipher
    (
        installationId: Guid,
        key: byte array,
        active: Guid,
        admitted: Set<Guid>,
        allowance: int64,
        ledger: LedgerVerifier
    ) =
    let identityBytes = 16

    let derive label salt =
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            key,
            MasterKey.Size,
            salt,
            Encoding.UTF8.GetBytes("claimgrind/" + label)
        )

    // Equality keys deliberately survive an encryption rotation; the comparison data remains erasable.
    let attachmentKey = derive "attachment-digest" Array.empty
    let saltKey = derive "compartment-salt-fingerprint" Array.empty
    let exportCursorKey = derive "export-cursor" (active.ToByteArray(true))
    let approvedReadKey = derive "approved-read" (active.ToByteArray(true))
    // Survives encryption rotation so one principal keeps one tag for the installation's life.
    let principalTagKey = derive "principal-tag" Array.empty
    // The table then does not tell which of the provider's sessions a stored one belongs to.
    let providerSessionKey = derive "provider-session" Array.empty
    let accessRequestKey = derive "access-request-row" Array.empty
    // Digests the resident read model in process; it never leaves the process.
    let readModelKey = derive "read-model-digest" Array.empty
    // Tokens for the resident read model's search postings; they never leave the process.
    let searchTokenKey = derive "read-model-search-token" Array.empty
    // The web key ring is replaceable: a lost ring only signs browsers out.
    let keyRingKey = derive "web-key-ring" Array.empty

    let keyRingAad = CipherEnvelope.associatedData "web-key-ring" installationId []
    let residentAad = CipherEnvelope.associatedData "read-model-text" installationId []

    let mutable remaining = allowance

    let identity (generation: Guid) = generation.ToByteArray(true)

    let mutable disposed = false

    // Unsalted envelopes use one key per purpose and generation. Its bytes are derived once, and
    // each thread keeps its own AES-GCM instance, which is not safe for concurrent use. Both are
    // zeroed and disposed with the cipher; a later generation set is a new cipher.
    let keys =
        Collections.Concurrent.ConcurrentDictionary<struct (string * Guid), byte array>()

    let engines =
        new Threading.ThreadLocal<Collections.Generic.Dictionary<struct (string * Guid), AesGcm>>(
            (fun () -> Collections.Generic.Dictionary()),
            true
        )

    let engine purpose generation =
        ObjectDisposedException.ThrowIf(disposed, typeof<InstallationCipher>)
        let slot = struct (purpose, generation)
        let owned = engines.Value

        match owned.TryGetValue slot with
        | true, aes -> aes
        | _ ->
            let key =
                keys.GetOrAdd(
                    slot,
                    fun struct (purpose, generation) -> derive purpose (identity generation)
                )

            let aes = new AesGcm(key, CipherEnvelope.tagBytes)
            owned[slot] <- aes
            aes

    let seal purpose salt aad (plain: ReadOnlySpan<byte>) =
        let generation = identity active

        if Array.isEmpty salt then
            CipherEnvelope.sealWith (engine purpose active) (Array.append generation aad) plain
            |> Array.append generation
        else
            let useKey = derive purpose (Array.append generation salt)

            try
                CipherEnvelope.seal useKey (Array.append generation aad) plain
                |> Array.append (Array.append generation salt)
            finally
                CryptographicOperations.ZeroMemory useKey

    let durableSeal purpose aad (plain: ReadOnlySpan<byte>) =
        if System.Threading.Interlocked.Decrement(&remaining) < 0L then
            invalidOp "Durable encryption requires an unused reservation."

        seal purpose Array.empty aad plain

    let openSealed purpose saltLength aad (envelope: byte array) activeOnly =
        if envelope.Length < CipherEnvelope.overhead + identityBytes + saltLength then
            raise (CryptographicException "Invalid data envelope size.")

        let generation = Guid(ReadOnlySpan<byte>(envelope, 0, identityBytes), true)

        if not (admitted.Contains generation) || (activeOnly && generation <> active) then
            raise (CryptographicException "The encryption generation is unavailable.")

        let generationBytes = identity generation
        let headerLength = identityBytes + saltLength

        if saltLength = 0 then
            CipherEnvelope.openWith
                (engine purpose generation)
                (Array.append generationBytes aad)
                envelope[headerLength..]
        else
            let useKey = derive purpose envelope[0 .. headerLength - 1]

            try
                CipherEnvelope.openEnvelope
                    useKey
                    (Array.append generationBytes aad)
                    envelope[headerLength..]
            finally
                CryptographicOperations.ZeroMemory useKey

    let blob label (caseId: Guid) (blobId: Guid) =
        CipherEnvelope.associatedData
            label
            installationId
            [ caseId.ToString("D"); blobId.ToString("D") ]

    let compartment label (sequence: int64) (ordinal: int) ownerKind (ownerId: Guid) =
        CipherEnvelope.associatedData
            label
            installationId
            [
                sequence.ToString(CultureInfo.InvariantCulture)
                ordinal.ToString(CultureInfo.InvariantCulture)
                ownerKind
                ownerId.ToString("D")
            ]

    let decrypt purpose aad payload =
        try
            openSealed purpose 0 aad payload false
        with :? CryptographicException ->
            raise (RecordCorruptException "Stored data authentication failed.")

    member _.InstallationId = installationId
    member _.Generation = active

    /// The cached unsalted keys by generation, for tests of their lifetime.
    member internal _.CachedKeys =
        keys
        |> Seq.map (fun pair -> (let struct (_, generation) = pair.Key in generation), pair.Value)
        |> List.ofSeq

    /// Verifies ledger signatures against the installation's pinned public key.
    member _.Ledger = ledger

    member _.ForEncryption(count) =
        new InstallationCipher(installationId, Array.copy key, active, admitted, count, ledger)

    member _.SealCursor(purpose, requester: Guid, plain: byte array) =
        let aad =
            CipherEnvelope.associatedData purpose installationId [ requester.ToString("D") ]

        seal "cursor" (RandomNumberGenerator.GetBytes 32) aad (ReadOnlySpan plain)
        |> System.Buffers.Text.Base64Url.EncodeToString

    member _.OpenCursor(purpose, requester: Guid, token: string) =
        try
            let envelope = System.Buffers.Text.Base64Url.DecodeFromChars(token.AsSpan())
            let canonical = System.Buffers.Text.Base64Url.EncodeToString envelope

            if canonical <> token then
                None
            else
                let aad =
                    CipherEnvelope.associatedData purpose installationId [ requester.ToString("D") ]

                Some(openSealed "cursor" 32 aad envelope true)
        with
        | :? FormatException
        | :? CryptographicException -> None

    member _.Wrap(master: MasterKey) =
        let salt = RandomNumberGenerator.GetBytes 32
        let aad = CipherEnvelope.dataKeyBinding installationId ledger

        // Each wrapping operation uses its own HKDF key and a fresh GCM IV.
        let wrappingKey =
            HKDF.DeriveKey(HashAlgorithmName.SHA256, master.Bytes, MasterKey.Size, salt, aad)

        try
            CipherEnvelope.seal wrappingKey aad (ReadOnlySpan key) |> Array.append salt
        finally
            CryptographicOperations.ZeroMemory wrappingKey

    member _.EncryptBlob(caseId, blobId, payload: ReadOnlyMemory<byte>) =
        durableSeal "attachment" (blob "attachment" caseId blobId) payload.Span

    member _.KeyAttachment(attachment: VerifiedAttachment) =
        HMACSHA256.HashData(ReadOnlySpan<byte> attachmentKey, VerifiedAttachment.bytes attachment)

    member _.DecryptBlob(caseId, blobId, payload) =
        decrypt "attachment" (blob "attachment" caseId blobId) payload

    member _.AttachmentDigest(payload: byte array) =
        HMACSHA256.HashData(attachmentKey, payload)

    member _.EncryptCompartment(sequence, ordinal, ownerKind, ownerId, payload: byte array) =
        durableSeal
            "compartment"
            (compartment "compartment" sequence ordinal ownerKind ownerId)
            (ReadOnlySpan payload)

    member _.DecryptCompartment(sequence, ordinal, ownerKind, ownerId, payload) =
        decrypt "compartment" (compartment "compartment" sequence ordinal ownerKind ownerId) payload

    member _.EncryptCompartmentSalt(sequence, ordinal, ownerKind, ownerId, salt: byte array) =
        durableSeal
            "compartment-salt"
            (compartment "compartment-salt" sequence ordinal ownerKind ownerId)
            (ReadOnlySpan salt)

    member _.DecryptCompartmentSalt(sequence, ordinal, ownerKind, ownerId, payload) =
        decrypt
            "compartment-salt"
            (compartment "compartment-salt" sequence ordinal ownerKind ownerId)
            payload

    member _.ExportCursorCommitment(payload: byte array) =
        HMACSHA256.HashData(exportCursorKey, payload)

    member _.ApprovedReadCommitment(payload: byte array) =
        HMACSHA256.HashData(approvedReadKey, payload)

    member _.SaltFingerprint(salt: byte array) = HMACSHA256.HashData(saltKey, salt)

    /// Encrypts a web key-ring element at rest under the installation data key.
    member _.SealKeyRing(plain: byte array) =
        CipherEnvelope.seal keyRingKey keyRingAad (ReadOnlySpan plain)

    /// Opens a key-ring element; another installation's or a changed element is refused.
    member _.OpenKeyRing(envelope: byte array) =
        CipherEnvelope.openEnvelope keyRingKey keyRingAad envelope

    /// A keyed, stable label for a principal that names it in logs without its issuer or subject.
    member _.PrincipalTag(principal: ClaimGrind.Domain.PrincipalKey) =
        let natural =
            Encoding.UTF8.GetBytes(ClaimGrind.Domain.PrincipalKey.naturalKey principal)

        let mac = HMACSHA256.HashData(principalTagKey, natural)

        Convert.ToBase64String(mac, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    /// The keyed tag under which sessions keep the provider's name for its own session.
    member _.ProviderSessionTag(issuer: Uri, name: string) =
        // An address holds no line break, so the two parts cannot run into each other.
        HMACSHA256.HashData(
            providerSessionKey,
            Encoding.UTF8.GetBytes(issuer.AbsoluteUri + "\n" + name)
        )
        |> Convert.ToHexStringLower

    /// HMAC-SHA-256 of an access-request row's canonical encoding, under a key only holders of
    /// the installation data key derive.
    member _.AccessRequestMac(canonical: byte array) =
        HMACSHA256.HashData(accessRequestKey, canonical)

    /// An HMAC-SHA-256 for the resident read model's private values; the caller disposes it.
    member _.ReadModelMac() =
        IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, readModelKey)

    /// A keyed token state for search pieces; the caller disposes it.
    member _.SearchTokens() =
        ObjectDisposedException.ThrowIf(disposed, typeof<InstallationCipher>)
        new SearchTokens(searchTokenKey)

    /// Seals text the resident read model keeps in process memory for one owner. The key does
    /// not depend on the encryption generation, because nothing sealed with it is stored.
    member _.SealResident(owner: Guid, plain: byte array) =
        CipherEnvelope.sealWith
            (engine "read-model-text" Guid.Empty)
            (Array.append residentAad (owner.ToByteArray true))
            (ReadOnlySpan<byte> plain)

    /// Opens text sealed by `SealResident` for the same owner.
    member _.OpenResident(owner: Guid, envelope: byte array) =
        CipherEnvelope.openWith
            (engine "read-model-text" Guid.Empty)
            (Array.append residentAad (owner.ToByteArray true))
            envelope

    interface IDisposable with
        member _.Dispose() =
            disposed <- true

            for aes in engines.Values do
                for engine in aes.Values do
                    engine.Dispose()

            engines.Dispose()

            for cached in keys.Values do
                CryptographicOperations.ZeroMemory cached

            keys.Clear()
            CryptographicOperations.ZeroMemory key
            CryptographicOperations.ZeroMemory accessRequestKey
            CryptographicOperations.ZeroMemory readModelKey
            CryptographicOperations.ZeroMemory searchTokenKey
            CryptographicOperations.ZeroMemory attachmentKey
            CryptographicOperations.ZeroMemory saltKey
            CryptographicOperations.ZeroMemory exportCursorKey
            CryptographicOperations.ZeroMemory approvedReadKey
            CryptographicOperations.ZeroMemory principalTagKey
            CryptographicOperations.ZeroMemory keyRingKey

module internal InstallationCipher =
    // Two values per retained compartment and at most one attachment per operation.
    let operationAllowance =
        int64 (2 * ClaimGrind.RecordFormat.OperationStructure.MaximumCompartments + 1)

    let envelopeOverhead = 16 + CipherEnvelope.overhead
    let wrappedKeyBytes = 32 + MasterKey.Size + CipherEnvelope.overhead

    let create installationId ledger =
        let active = Guid.NewGuid()

        new InstallationCipher(
            installationId,
            RandomNumberGenerator.GetBytes MasterKey.Size,
            active,
            Set.singleton active,
            operationAllowance,
            ledger
        )

    let unwrap
        (master: MasterKey)
        installationId
        active
        (admitted: Set<Guid>)
        (wrapped: byte array)
        ledger
        =
        if wrapped.Length <> wrappedKeyBytes || not (admitted.Contains active) then
            raise (OperatorFaultException OperatorFault.DataKeyInvalid)

        let aad = CipherEnvelope.dataKeyBinding installationId ledger

        let wrappingKey =
            HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                master.Bytes,
                MasterKey.Size,
                wrapped[0..31],
                aad
            )

        let key =
            try
                try
                    CipherEnvelope.openEnvelope wrappingKey aad wrapped[32..]
                with :? CryptographicException ->
                    raise (OperatorFaultException OperatorFault.DataKeyInvalid)
            finally
                CryptographicOperations.ZeroMemory wrappingKey

        new InstallationCipher(installationId, key, active, admitted, 0L, ledger)
