namespace ClaimGrind.Wire

open ClaimGrind.Json

module ApprovalCodecs =
    open Codec

    let private request =
        tagged
            "ApprovalRequest"
            [
                variant
                    "CHANGE"
                    ApprovalRequest.Change
                    (function
                    | ApprovalRequest.Change submission -> Some submission
                    | _ -> None)
                    (record id |> field "submission" id OperationSubmissionCodecs.submission)
                variant
                    "DISCLOSURE_TRAIL"
                    ApprovalRequest.DisclosureTrail
                    (function
                    | ApprovalRequest.DisclosureTrail(id, request) -> Some(id, request)
                    | _ -> None)
                    (record (fun approval request -> approval, request)
                     |> field "approvalId" fst uuid
                     |> field "request" snd RequestCodecs.disclosureTrailRequest)
            ]

    let start =
        (record (fun request language ->
            {
                ApprovalStart.Request = request
                ApprovalStart.Language = language
            })
        : Fields<ApprovalStart, _>)
        |> field "request" _.Request request
        |> optionalField "language" _.Language text
        |> build
        |> named "ApprovalStart"

    let handoff =
        (record (fun location -> { ApprovalHandoff.Location = location })
        : Fields<ApprovalHandoff, _>)
        |> field "location" _.Location ResponseScalars.nonempty
        |> build
        |> named "ApprovalHandoff"
