namespace ClaimGrind.Application

open System
open System.Security.Cryptography
open System.Text

/// The database login that appended a ledger entry is part of what its signature and seal attest.
module LedgerAttestation =
    let private domain = Encoding.ASCII.GetBytes "claimgrind ledger entry v2"

    /// SHA-256 over the domain, the entry hash and the appending login; storage computes the same
    /// digest from its own session login before it accepts the seal.
    let digest (entryHash: byte array) (login: string) =
        SHA256.HashData(Array.concat [ domain; [| 0uy |]; entryHash; Encoding.UTF8.GetBytes login ])

    /// The login each kind of authority appends through, as the baseline grants it.
    let applicationLogin = "claimgrind_runtime"
    let operatorLogin = "claimgrind_admin"

/// Verifies ledger entry signatures with an installation's pinned ECDSA P-256 public key.
[<Sealed>]
type LedgerVerifier internal (publicKey: byte array) =
    let key =
        let key = ECDsa.Create()
        key.ImportSubjectPublicKeyInfo(ReadOnlySpan publicKey) |> ignore
        key

    /// The pinned key as DER SubjectPublicKeyInfo.
    member _.PublicKey = Array.copy publicKey

    /// True when the signature is the installation key's P1363 signature of the entry hash.
    member _.Verifies(entryHash: byte array, signature: byte array) =
        signature.Length = LedgerVerifier.SignatureSize
        && lock key (fun () ->
            key.VerifyHash(
                ReadOnlySpan entryHash,
                ReadOnlySpan signature,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            ))

    static member SignatureSize = 64

module LedgerVerifier =
    /// Admits a DER SubjectPublicKeyInfo holding an ECDSA P-256 key.
    let admit (publicKey: byte array) =
        try
            use probe = ECDsa.Create()
            probe.ImportSubjectPublicKeyInfo(ReadOnlySpan publicKey) |> ignore

            if probe.KeySize = 256 && probe.ExportSubjectPublicKeyInfo() = publicKey then
                Some(LedgerVerifier(Array.copy publicKey))
            else
                None
        with :? CryptographicException ->
            None

/// The ledger signing key admitted from a private file at a host boundary. It signs every accepted
/// entry and derives the seal that storage requires before it appends one.
[<Sealed>]
type LedgerSigningKey internal (key: ECDsa, publicKey: byte array, sealKey: byte array) =
    /// The public half as DER SubjectPublicKeyInfo, as an installation pins it.
    member _.PublicKey = Array.copy publicKey

    member _.Verifier = LedgerVerifier(Array.copy publicKey)

    member _.Sign(entryHash: byte array) =
        lock key (fun () ->
            key.SignHash(entryHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))

    /// HMAC-SHA-256 of the entry hash under the seal key storage holds.
    member _.Seal(entryHash: byte array) = HMACSHA256.HashData(sealKey, entryHash)

    member internal _.SealKey = Array.copy sealKey

    interface IDisposable with
        member _.Dispose() =
            key.Dispose()
            CryptographicOperations.ZeroMemory sealKey

module LedgerSigningKey =
    let private sealInfo = Encoding.ASCII.GetBytes "claimgrind ledger seal v1"

    /// Admits a PKCS#8 PEM ECDSA P-256 private key and nothing else.
    let admit (pem: string) =
        let key = ECDsa.Create()

        try
            key.ImportFromPem(pem.AsSpan())
            let parameters = key.ExportParameters true

            let curve = parameters.Curve.Oid

            let p256 =
                parameters.Curve.IsNamed
                && (curve.Value = "1.2.840.10045.3.1.7"
                    || curve.FriendlyName = "nistP256"
                    || curve.FriendlyName = "ECDSA_P256")

            match parameters.D with
            | null ->
                key.Dispose()
                None
            | _ when not p256 ->
                key.Dispose()
                None
            | scalar ->
                let sealKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, scalar, 32, [||], sealInfo)
                CryptographicOperations.ZeroMemory scalar
                Some(new LedgerSigningKey(key, key.ExportSubjectPublicKeyInfo(), sealKey))
        with
        | :? ArgumentException
        | :? CryptographicException ->
            key.Dispose()
            None
