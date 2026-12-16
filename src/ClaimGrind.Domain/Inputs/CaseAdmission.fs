namespace ClaimGrind.Domain.Inputs

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes

module internal CaseAdmission =
    let offline _ = FieldValue.admitWithoutBusinessDate

    /// Equality with accepted state preserves existing reassertion semantics; omission never re-admits.
    let fieldAdmission (decision: DecisionContext) (before: CaseContent option) =
        let previous =
            before
            |> Option.map (fun claim ->
                CaseFields.groupValues claim.Registration claim.Finance.Decision |> Map.ofList)
            |> Option.defaultValue Map.empty

        let admit =
            decision.BusinessDate
            |> Option.map FieldValue.admit
            |> Option.defaultValue FieldValue.admitWithoutBusinessDate

        fun field value ->
            if
                decision.Lifetime = DecisionLifetime.Recorded
                || Map.tryFind field previous = Some value
            then
                Ok value
            else
                admit value
                |> Result.mapError (function
                    | Violation.FutureDate when field = BusinessField.ReceivedDate ->
                        Violation.ReceivedDateFuture
                    | violation -> violation)
