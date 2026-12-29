namespace ClaimGrind.Domain.Tasks

open ClaimGrind.Domain

/// Shared declaration constructors express input structure; each task owns its chosen inputs and rules.
module internal Declarations =
    let target value = TaskInputId.Target value
    let field value = target (InputTarget.Field value)

    let required input =
        TaskInputDeclaration.create TaskInputMode.Required input

    let optional input =
        TaskInputDeclaration.create TaskInputMode.Optional input

    let retained input =
        { input with
            Retention = InputRetention.Retained
        }

    let bound input =
        { retained input with
            Source = InputSource.Binding
        }

    let operation = required (target InputTarget.OperationId)
    let caseTarget = required (field BusinessField.CaseReference) |> bound
    let revision = required (target InputTarget.ExpectedRevision)

    let private groupInputs mode group =
        BusinessField.ofGroup group
        |> List.map (fun field ->
            let selected =
                if
                    mode = TaskInputMode.Required && (BusinessField.describe field).AllowsAbsence
                then
                    TaskInputMode.Optional
                else
                    mode

            { TaskInputDeclaration.create selected (TaskInputId.Target(InputTarget.Field field)) with
                Clearable =
                    mode = TaskInputMode.Update && (BusinessField.describe field).AllowsAbsence
            })

    let independentGroup mode group = groupInputs mode group

    let group mode recordGroup =
        groupInputs mode recordGroup
        |> List.map (fun input ->
            match input.Input with
            | TaskInputId.Target(InputTarget.Field name) ->
                { input with
                    PairedWith = (BusinessField.describe name).Pairs |> Option.map field
                }
            | _ -> input)

    let private createWithReview
        token
        aggregate
        target
        creates
        family
        consequence
        accessEffect
        review
        capabilities
        inputs
        collections
        =
        if review = TaskReview.Implicit && consequence <> Consequence.Routine then
            invalidArg (nameof review) "Implicit review requires a routine task."

        {
            Id = TaskId.ofLiteral token
            Exposure = TaskExposure.Client
            Aggregate = aggregate
            Target = target
            Creates = creates
            Selection = None
            Family = family
            Consequence = consequence
            AccessEffect = accessEffect
            Review = review
            RequiresErasureReview = false
            Execution = TaskExecution.Structured
            Capabilities = capabilities
            ActivitySubject =
                match target with
                | ActSubject.Attachment -> ActivitySubjectKind.Attachment
                | ActSubject.Reminder -> ActivitySubjectKind.Reminder
                | ActSubject.Party -> ActivitySubjectKind.Party
                | ActSubject.Note -> ActivitySubjectKind.Note
                | _ -> ActivitySubjectKind.ActOnly
            Inputs = inputs
            Collections = collections
        }

    let create
        token
        aggregate
        target
        creates
        family
        consequence
        accessEffect
        capabilities
        inputs
        collections
        =
        createWithReview
            token
            aggregate
            target
            creates
            family
            consequence
            accessEffect
            TaskReview.Required
            capabilities
            inputs
            collections

    /// A command on a case. It cannot change access or identity, which only a person's record holds:
    /// FamilyParts.applyWith refuses every change of a person that such a command would make.
    let familyWithReview token target creates family consequence review capabilities inputs =
        createWithReview
            token
            AggregateKind.Family
            target
            creates
            family
            consequence
            AccessEffect.Unaffected
            review
            capabilities
            inputs
            []

    let family token target creates family consequence capabilities inputs =
        familyWithReview
            token
            target
            creates
            family
            consequence
            TaskReview.Required
            capabilities
            inputs

    let withActivitySubject subject (declaration: TaskDeclaration) =
        { declaration with
            ActivitySubject = subject
        }

    let signInIdentity =
        [ InputTarget.PrincipalIssuer; InputTarget.PrincipalSubject ]
        |> List.map (target >> required)

    let principal = required (target InputTarget.PrincipalKind) :: signInIdentity

    let profile =
        [
            required (target InputTarget.ProfileDisplayName)
            optional (target InputTarget.ProfileContact)
        ]

    let grantSelection =
        [
            required (target InputTarget.Role)
            required TaskInputId.Scope
            optional (field BusinessField.CaseReference)
            optional TaskInputId.CaseId
        ]
        |> List.map retained

    // Admission constraints belong to assigning roles, not selecting stored roles for removal.
    let grantAdmission =
        grantSelection
        |> List.map (fun input ->
            if input.Input <> target InputTarget.Role then
                input
            else
                { input with
                    ChoicesWhen =
                        [
                            {
                                Input = TaskInputId.Scope
                                Value = ScopeKind.token ScopeKind.Case
                                Choices =
                                    Role.all
                                    |> List.filter (fun role ->
                                        List.contains ScopeKind.Case (Access.roleScopes role))
                                    |> List.map Role.token
                            }
                            {
                                Input = target InputTarget.PrincipalKind
                                Value = PrincipalKind.serviceToken
                                Choices =
                                    Role.all
                                    |> List.filter (Access.humanOnlyRole >> not)
                                    |> List.map Role.token
                            }
                        ]
                })

    let availability declaration blocked =
        {
            Seeds = Map.empty
            Selections = Set.empty
            Editable = TaskDeclaration.editableInputs declaration
            Choices = Map.empty
            Applicable = not (Option.exists Refusal.inapplicableForOffer blocked)
            Blocked = blocked
            Recommendation = None
        }
