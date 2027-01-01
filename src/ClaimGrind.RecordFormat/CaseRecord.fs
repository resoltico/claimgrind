namespace ClaimGrind.RecordFormat

open ClaimGrind.Json
open ClaimGrind.Domain

module CaseRecord =
    let private live (snapshot: CaseSnapshot) =
        LiveCase.ofState snapshot.State
        |> Option.defaultWith (fun () ->
            invalidArg (nameof snapshot) "A payload requires live case fields.")

    let private codec reference : Codec<CaseSnapshot> =
        Codec.record (fun caseId revision state ->
            {
                CaseId = caseId
                Reference = reference
                Revision = revision
                State = LiveCase.toState state
            })
        |> Codec.field
            "caseId"
            (fun (snapshot: CaseSnapshot) -> snapshot.CaseId)
            (Codec.uuid |> Codec.map (CaseId.create >> Option.get) CaseId.value)
        |> Codec.field
            "revision"
            (fun (snapshot: CaseSnapshot) -> snapshot.Revision)
            (Codec.integer 1L JsonValue.MaximumInteger
             |> Codec.map (Revision.create >> Option.get) Revision.value)
        |> Codec.field "state" live RecordCodecs.liveState
        |> Codec.build

        |> Codec.named "CaseSnapshotRecord"

    let private validate snapshot =
        match ClaimGrind.Domain.Aggregates.CaseFamily.validateSnapshot snapshot with
        | Ok _ -> Ok snapshot
        | Error _ ->
            Error
                {
                    Field = "$.fields"
                    Message = "Invalid accepted case format."
                }

    let encodeSnapshot snapshot =
        match validate snapshot with
        | Error _ -> invalidArg (nameof snapshot) "Invalid accepted case format."
        | Ok { State = CaseState.Erased } -> Array.empty
        | Ok value -> (codec value.Reference).Write value |> CanonicalWriter.bytes

    let decodeSnapshot reference bytes =
        Codec.decode Compartment.MaximumContentBytes (codec reference) bytes
        |> Result.mapError (fun problem ->
            {
                Field = problem.Path
                Message = ProblemReason.text problem.Reason
            })
        |> Result.bind validate
