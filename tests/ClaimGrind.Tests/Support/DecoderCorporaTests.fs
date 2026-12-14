module ClaimGrind.Tests.DecoderCorporaTests

open Expecto
open Hedgehog.FSharp

[<Tests>]
let tests =
    testCase "byte edits change their control without changing the original bytes" (fun () ->
        let empty = [||]
        let one = [| 0xffuy |]
        let several = [| 0uy; 0x7fuy; 0xffuy |]

        let changes =
            property {
                let! editedEmpty = DecoderCorpora.mutated empty
                let! editedOne = DecoderCorpora.mutated one
                let! editedSeveral = DecoderCorpora.mutated several

                return editedEmpty.Length = 1 && editedOne <> one && editedSeveral <> several
            }

        PropertyHarness.run "effective byte edits" changes
        Expect.equal one [| 0xffuy |] "The single-byte seed is unmodified"
        Expect.equal several [| 0uy; 0x7fuy; 0xffuy |] "The multi-byte seed is unmodified")
