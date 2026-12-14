namespace ClaimGrind.Domain.Tasks

open System
open ClaimGrind.Domain
open ClaimGrind.Domain.Inputs

module internal PersonInputs =
    let private signInIdentity inputs =
        Admission.map2
            (fun issuer subject -> issuer, subject)
            (Parsing.text InputTarget.PrincipalIssuer inputs)
            (Parsing.text InputTarget.PrincipalSubject inputs)

    let identity kind inputs =
        signInIdentity inputs
        |> Result.bind (fun (issuer, subject) -> PrincipalKey.ofKind kind issuer subject)

    let principal inputs =
        let kind =
            Parsing.text InputTarget.PrincipalKind inputs
            |> Result.bind (fun raw ->
                Vocabulary.tryParse PrincipalKind.vocabulary raw
                |> Option.map Ok
                |> Option.defaultValue (
                    Error(
                        Refusal.invalidInput (InputTarget.PrincipalKind, Violation.PrincipalFormat)
                    )
                ))

        Admission.map2
            (fun kind (issuer, subject) -> kind, issuer, subject)
            kind
            (signInIdentity inputs)
        |> Result.bind (fun (kind, issuer, subject) -> PrincipalKey.ofKind kind issuer subject)

    let private profileTarget =
        function
        | ActorProfileField.DisplayName -> InputTarget.ProfileDisplayName
        | ActorProfileField.Contact -> InputTarget.ProfileContact
        | ActorProfileField.DigestEmail -> InputTarget.ProfileDigestEmail

    let profile inputs =
        Admission.map2
            (fun (name, contact) email ->
                {
                    ActorProfileInput.DisplayName = name
                    Contact = contact
                    DigestEmail = email
                })
            (Admission.map2
                (fun name contact -> name, contact)
                (Parsing.text InputTarget.ProfileDisplayName inputs)
                (Parsing.optionalText InputTarget.ProfileContact inputs))
            (Parsing.optionalText InputTarget.ProfileDigestEmail inputs)
        |> Result.bind (fun input ->
            ActorProfile.restore input
            |> Result.mapError (fun issues ->
                issues
                |> List.map (fun (field, violation) ->
                    {
                        InputIssue.Target = profileTarget field
                        Violation = violation
                        Row = None
                    })
                |> InputIssues.ofList
                |> Option.get
                |> Refusal.InvalidInput))

    let admitProfile (context: TaskContext) profile =
        if context.Decision.Lifetime = DecisionLifetime.Recorded then
            Ok profile
        else
            ActorProfile.admit profile
            |> Result.mapError (fun issues ->
                issues
                |> List.map (fun (field, violation) ->
                    {
                        InputIssue.Target = profileTarget field
                        Violation = violation
                        Row = None
                    })
                |> InputIssues.ofList
                |> Option.get
                |> Refusal.InvalidInput)

    let grant (inputs: InputMap) =
        let role =
            Parsing.text InputTarget.Role inputs
            |> Result.bind (fun raw ->
                Role.all
                |> List.tryFind (fun role -> Role.token role = raw)
                |> Option.map Ok
                |> Option.defaultValue (
                    Error(Refusal.invalidInput (InputTarget.Role, Violation.TextRequired))
                ))

        let scope = GrantScopeInput.parse inputs.Values

        Admission.map2
            (fun role scope ->
                {
                    GrantInput.Role = role
                    Scope = scope
                })
            role
            scope

    let grants minimum (inputs: InputMap) =
        let rows =
            Map.tryFind TaskCollectionId.PeopleGrants inputs.Collections
            |> Option.defaultValue []

        if rows.Length < minimum then
            Error(
                Refusal.invalidInput (
                    InputTarget.Grants,
                    Violation.GrantCountRange PeopleAdmission.MaximumGrants
                )
            )
        else
            rows
            |> List.map (fun row ->
                let input = InputMap.create row.Values Map.empty |> Option.get

                grant input
                |> Result.mapError (function
                    | Refusal.InvalidInput issues ->
                        Refusal.InvalidInput(InputIssues.atRow row.Target issues)
                    | refusal -> refusal))
            |> Parsing.collect
