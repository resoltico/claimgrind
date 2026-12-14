module ClaimGrind.Tests.DiagnosticRegistryTests

open Expecto
open ClaimGrind.TestSupport
open ClaimGrind.Wire
open ClaimGrind.Presentation

[<Tests>]
let tests =
    testList
        "diagnostic ownership"
        [
            testCase "registry rejects duplicate codes across families" (fun () ->
                let first =
                    {
                        DiagnosticCode.Code = "DUPLICATE"
                        MessageKey = "diagnostic.DUPLICATE"
                        Parameters = []
                    }

                let second =
                    { first with
                        MessageKey = "host.DUPLICATE"
                    }

                Expect.hasLength
                    (DiagnosticCode.create [ first ] |> Map.toList)
                    1
                    "A declared diagnostic is retained"

                Expect.throws
                    (fun () -> DiagnosticCode.create [ first; second ] |> ignore)
                    "The actual constructor rejects an ambiguous identity")
            testCase "registry retains direct keys and declared parameter contracts" (fun () ->
                Expect.equal
                    (DiagnosticCode.key "INTERNAL")
                    "host.INTERNAL"
                    "Canonical host code is unambiguous"

                let tooLong = DiagnosticCode.all["TOO_LONG"]
                Expect.equal tooLong.MessageKey "diagnostic.TOO_LONG" "An issue resolves directly"

                Expect.equal
                    (tooLong.Parameters |> List.map _.Name)
                    [ "maximumCharacters" ]
                    "The declared argument survives aggregation"

                Expect.throws
                    (fun () -> DiagnosticCode.key "UNDECLARED" |> ignore)
                    "No guessed message key is admitted")
        ]
