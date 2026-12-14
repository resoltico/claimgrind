module ClaimGrind.Tests.Tasks.CaseChangeReferenceTests

open ClaimGrind.Domain
open ClaimGrind.Domain.Tasks
open Expecto

[<Tests>]
let retired =
    testCase "retired reference tools and authored reference shapes remain unavailable" (fun () ->
        Expect.isNone
            (Registry.find (TaskId.ofLiteral "case.changeReference"))
            "The retired operation has no declaration"

        Expect.isError
            (CaseReference.parse "AUTHORED-REFERENCE")
            "Only issued reference shapes can be selected")
