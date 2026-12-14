namespace ClaimGrind.RecordFormat

open ClaimGrind.ValueFormat
open System
open ClaimGrind.Domain
open ClaimGrind.Json


module internal RecordCodecs =
    open Codec

    let private tagged name variants = Codec.taggedOn "kind" name variants

    let private members group =
        CaseFields.ofGroup group
        |> List.map (fun field -> field, (BusinessField.describe field).Kind)

    let role = enumeration (Vocabulary.entries Role.vocabulary)

    let private scalar parse format =
        text
        |> interpret
            (fun path raw ->
                parse raw
                |> Result.mapError (fun _ ->
                    {
                        Path = path
                        Reason = "Invalid accepted scalar format."
                    }))
            format

    let private acceptedGroup group create values =
        members group
        |> List.map (fun (field, kind) ->
            let declaration = BusinessField.describe field
            let value = scalar (FieldValue.parse kind) FieldValue.format

            let value =
                if declaration.AllowsAbsence then
                    nullable value
                else
                    value |> map Some Option.get

            field, declaration.Key, declaration.AllowsAbsence, value)
        |> Codec.fieldMapWithPresence
        |> interpret
            (fun path fields ->
                fields
                |> Map.toList
                |> List.choose (fun (field, value) ->
                    value |> Option.map (fun value -> field, value))
                |> create
                |> Result.mapError (fun reason -> { Path = path; Reason = reason }))
            (values >> List.map (fun (field, value) -> field, Some value) >> Map.ofList)

    let registration =
        acceptedGroup RecordGroup.Registration Registration.create Registration.values

    let decision =
        acceptedGroup RecordGroup.Decision Decision.create Decision.values
        |> named "Decision"

    let caseFields =
        (record (fun handling registration finance ->
            {
                CaseFields.Handling = handling
                Registration = registration
                Finance = finance
            })
        : Fields<CaseFields, _>)
        |> field "handling" _.Handling HandlingCodecs.value
        |> field "registration" _.Registration registration
        |> field "finance" _.Finance (FinancialCodecs.position decision)
        |> build

    let private liveStateWith name codec =
        let fields = record id |> field "fields" id codec

        tagged
            name
            [
                variant
                    (Lifecycle.token Lifecycle.Active)
                    LiveCase.Active
                    (function
                    | LiveCase.Active fields -> Some fields
                    | _ -> None)
                    fields
                variant
                    (Lifecycle.token Lifecycle.Voided)
                    LiveCase.Voided
                    (function
                    | LiveCase.Voided fields -> Some fields
                    | _ -> None)
                    fields
            ]


    let liveState = liveStateWith "SnapshotRecord.State" caseFields
