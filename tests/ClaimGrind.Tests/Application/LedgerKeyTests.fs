/// The ledger signing key boundary admits ECDSA P-256 private keys only, and its signatures and
/// seals bind the exact entry hash.
module ClaimGrind.Tests.Application.LedgerKeyTests

open System.Security.Cryptography
open Expecto
open ClaimGrind.Application

let private pem (curve: ECCurve) =
    use key = ECDsa.Create curve
    key.ExportPkcs8PrivateKeyPem()

let private admitted () =
    LedgerSigningKey.admit (pem ECCurve.NamedCurves.nistP256)
    |> Option.defaultWith (fun () -> failtest "A P-256 PKCS#8 key is admitted")

let private hash (seed: byte) =
    Array.init 32 (fun index -> byte index ^^^ seed)

[<Tests>]
let tests =
    testList
        "Ledger signing key"
        [
            test "keys on other curves are refused" {
                Expect.isNone
                    (LedgerSigningKey.admit (pem ECCurve.NamedCurves.nistP384))
                    "P-384 is not the ledger curve"
            }

            test "a public key alone is refused" {
                use key = ECDsa.Create ECCurve.NamedCurves.nistP256

                Expect.isNone
                    (LedgerSigningKey.admit (key.ExportSubjectPublicKeyInfoPem()))
                    "No private scalar"
            }

            test "text that is not one key is refused" {
                Expect.isNone (LedgerSigningKey.admit "not a key") "Garbage"
                let p256 = pem ECCurve.NamedCurves.nistP256
                Expect.isNone (LedgerSigningKey.admit (p256 + p256)) "Two keys"

                use rsa = RSA.Create 2048
                Expect.isNone (LedgerSigningKey.admit (rsa.ExportPkcs8PrivateKeyPem())) "RSA"
            }

            test "a signature verifies only for its own hash and key" {
                use key = admitted ()
                use other = admitted ()
                let signature = key.Sign(hash 0uy)
                Expect.equal signature.Length LedgerVerifier.SignatureSize "P1363 signature size"

                Expect.isTrue
                    (key.Verifier.Verifies(hash 0uy, signature))
                    "The signed hash verifies"

                Expect.isFalse (key.Verifier.Verifies(hash 1uy, signature)) "Another hash does not"
                Expect.isFalse (other.Verifier.Verifies(hash 0uy, signature)) "Another key does not"

                let flipped = Array.copy signature
                flipped[10] <- flipped[10] ^^^ 1uy

                Expect.isFalse
                    (key.Verifier.Verifies(hash 0uy, flipped))
                    "A changed signature does not"

                Expect.isFalse
                    (key.Verifier.Verifies(hash 0uy, signature[..62]))
                    "A short signature does not"
            }

            test "the seal is HMAC-SHA-256 of the hash under a key derived from the private scalar" {
                let text = pem ECCurve.NamedCurves.nistP256
                use first = LedgerSigningKey.admit text |> Option.get
                use again = LedgerSigningKey.admit text |> Option.get
                use other = admitted ()

                Expect.equal
                    (first.Seal(hash 0uy))
                    (again.Seal(hash 0uy))
                    "The same key seals alike"

                Expect.notEqual
                    (first.Seal(hash 0uy))
                    (first.Seal(hash 1uy))
                    "The seal binds the hash"

                Expect.notEqual
                    (first.Seal(hash 0uy))
                    (other.Seal(hash 0uy))
                    "The seal binds the key"
            }

            test "only a DER P-256 public key is admitted as a pinned verifier" {
                use key = admitted ()
                Expect.isSome (LedgerVerifier.admit key.PublicKey) "The signing key's public half"
                Expect.isNone (LedgerVerifier.admit (Array.zeroCreate 91)) "Zero bytes"
                use p384 = ECDsa.Create ECCurve.NamedCurves.nistP384
                Expect.isNone (LedgerVerifier.admit (p384.ExportSubjectPublicKeyInfo())) "P-384"
            }
        ]
