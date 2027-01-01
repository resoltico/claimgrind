module ClaimGrind.Tests.ReplyStatusTests

open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Wire
open Expecto

[<Tests>]
let tests =
    testList
        "reply status"
        [
            testCase "only an unanchored change and an unavailable store leave 200" (fun () ->
                let special =
                    [
                        for kind in Vocabulary.all ReplyKind.vocabulary do
                            for fault in
                                None :: List.map Some (Vocabulary.all CoreFault.vocabulary) do
                                let status = ApplicationReplyHttp.status kind fault

                                if status <> 200 && (kind = ReplyKind.Failed || fault.IsNone) then
                                    ReplyKind.token kind,
                                    fault |> Option.map CoreFault.token,
                                    status
                    ]

                Expect.equal
                    (Set.ofList special)
                    (Set.ofList
                        [
                            "COMMITTED_UNANCHORED", None, 202
                            "FAILED", Some "CORE_STORE_UNAVAILABLE", 503
                        ])
                    "Every other reply is delivered with 200")
            testCase "a fault changes the status of a failed reply only" (fun () ->
                for kind in Vocabulary.all ReplyKind.vocabulary do
                    if kind <> ReplyKind.Failed then
                        for fault in Vocabulary.all CoreFault.vocabulary do
                            Expect.equal
                                (ApplicationReplyHttp.status kind (Some fault))
                                (ApplicationReplyHttp.status kind None)
                                "The kind alone decides")
            testCase "a refused or failed transfer is delivered by its own outcome" (fun () ->
                let export fault =
                    ExportFailure.Failed fault
                    |> ExportTransport.failureReply
                    |> ApplicationReplyHttp.ofReply

                let attachment fault =
                    AttachmentTransferFailure.Failed fault
                    |> AttachmentTransport.failureReply
                    |> ApplicationReplyHttp.ofReply

                for deliver in [ export; attachment ] do
                    Expect.equal (deliver CoreFault.StoreUnavailable) 503 "The store may return"
                    Expect.equal (deliver CoreFault.StoreIntegrityError) 200 "The failure is final")
        ]
