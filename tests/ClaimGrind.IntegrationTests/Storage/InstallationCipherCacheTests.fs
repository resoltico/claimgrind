module ClaimGrind.IntegrationTests.InstallationCipherCacheTests

open System
open System.Security.Cryptography
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage

let private installation = Guid.Parse "90000000-0000-4000-8000-000000000002"

let private ledger () =
    use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)

    LedgerVerifier.admit (key.ExportSubjectPublicKeyInfo())
    |> Option.defaultWith (fun () -> failtest "P-256 key admitted")

let private master () =
    MasterKey.admit (RandomNumberGenerator.GetBytes MasterKey.Size)
    |> Option.defaultWith (fun () -> failtest "Master key admitted")

let private seal (cipher: InstallationCipher) ordinal =
    use writing = cipher.ForEncryption 1L
    writing.EncryptCompartment(1L, ordinal, "FAMILY", installation, [| 1uy; 2uy; 3uy |])

[<Tests>]
let tests =
    testList
        "installation cipher key cache"
        [
            testCase "concurrent decryption on many threads agrees with serial decryption"
            <| fun () ->
                use cipher = InstallationCipher.create installation (ledger ())
                let envelopes = Array.init 64 (fun ordinal -> seal cipher ordinal)

                let opened = Array.zeroCreate<byte array>(envelopes.Length * 50)

                Parallel.For(
                    0,
                    opened.Length,
                    fun index ->
                        let ordinal = index % envelopes.Length

                        opened[index] <-
                            cipher.DecryptCompartment(
                                1L,
                                ordinal,
                                "FAMILY",
                                installation,
                                envelopes[ordinal]
                            )
                )
                |> ignore

                for value in opened do
                    Expect.sequenceEqual
                        value
                        [| 1uy; 2uy; 3uy |]
                        "Every thread opens the same plaintext"

            testCase "disposal zeroes cached keys and refuses later use"
            <| fun () ->
                let cipher = InstallationCipher.create installation (ledger ())
                let envelopes = seal cipher 0
                cipher.DecryptCompartment(1L, 0, "FAMILY", installation, envelopes) |> ignore
                let cached = cipher.CachedKeys
                Expect.isNonEmpty cached "Opening caches the generation's key"
                let held = cipher.HeldKeys
                Expect.isNonEmpty held "The cipher holds its named keys"
                (cipher :> IDisposable).Dispose()

                for key in held do
                    Expect.isTrue
                        (key |> Array.forall ((=) 0uy))
                        "A disposed cipher's named key is zeroed"

                for _, key in cached do
                    Expect.isTrue
                        (key |> Array.forall ((=) 0uy))
                        "A disposed cipher's cached key is zeroed"

                Expect.isEmpty cipher.CachedKeys "A disposed cipher keeps no cached key"

                Expect.throws
                    (fun () ->
                        cipher.DecryptCompartment(1L, 0, "FAMILY", installation, envelopes)
                        |> ignore)
                    "A disposed cipher refuses to open"

            testCase "a cipher loaded without a retired generation has no key for it and refuses it"
            <| fun () ->
                let verifier = ledger ()
                use key = master ()
                use earlier = InstallationCipher.create installation verifier
                let envelopes = seal earlier 0
                earlier.DecryptCompartment(1L, 0, "FAMILY", installation, envelopes) |> ignore

                Expect.contains
                    (earlier.CachedKeys |> List.map fst)
                    earlier.Generation
                    "The earlier cipher cached its generation's key"

                let wrapped = earlier.Wrap key
                let replacement = Guid.NewGuid()

                use later =
                    InstallationCipher.unwrap
                        key
                        installation
                        replacement
                        (Set.singleton replacement)
                        wrapped
                        verifier

                Expect.throws
                    (fun () ->
                        later.DecryptCompartment(1L, 0, "FAMILY", installation, envelopes)
                        |> ignore)
                    "The retired generation is refused"

                Expect.isFalse
                    (later.CachedKeys
                     |> List.exists (fun (generation, _) -> generation = earlier.Generation))
                    "No key for the retired generation is cached"
        ]
