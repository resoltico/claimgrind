namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application.Contracts

[<NoEquality; NoComparison>]
type internal InteractiveConsole =
    {
        IsInteractive: bool
        ReadLine: unit -> string option
        Write: byte array -> unit
    }

module internal CliConfirmation =
    let publicationTimeout = TimeSpan.FromSeconds 5.

    let confirmed language answer =
        let choices =
            [ CliMessage.ConfirmationYesWords, true; CliMessage.ConfirmationNoWords, false ]
            |> List.collect (fun (message, consent) ->
                MessageCatalogs.renderCli language message
                |> fun words -> words.Split('|', StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList
                |> List.map (fun word -> word, consent))

        answer
        |> Option.bind (fun (answer: string) ->
            choices
            |> List.tryPick (fun (word, consent) ->
                if String.Equals(answer.Trim(), word, StringComparison.OrdinalIgnoreCase) then
                    Some consent
                else
                    None))
        |> Option.defaultValue false

    let private promptForTarget (console: InteractiveConsole) language shown target =
        if not console.IsInteractive then
            false
        else
            MessageCatalogs.renderCli language (CliMessage.TypeConfirmationTarget shown)
            |> Encoding.UTF8.GetBytes
            |> console.Write

            match console.ReadLine() with
            | Some answer when String.Equals(answer, target, StringComparison.Ordinal) -> true
            | Some _ ->
                MessageCatalogs.render language "label.review.exactMismatch" Map.empty
                |> fun text -> Encoding.UTF8.GetBytes(text + "\n")
                |> console.Write

                false
            | None -> false

    let exactTarget console language target =
        promptForTarget console language (TerminalText.data target) target

    let exactConfirmation console language target =
        let text = ConfirmationTarget.text target

        match target with
        | ConfirmationTarget.Principal _ -> promptForTarget console language text text
        | _ -> exactTarget console language text

    let requiredTarget invocation =
        match Frames.value Api.operationExecute invocation with
        | Some input when OperationSubmission.requiresPrincipalConfirmation input.Task ->
            OperationSubmission.principalConfirmation input
            |> Option.map (PrincipalKey.toInput >> _.Subject >> ConfirmationTarget.principal)
        | Some input when TaskConsequences.ofTask input.Task = Consequence.Irreversible ->
            match input.Envelope.Binding with
            | OperationBinding.Case(CaseSelector.Reference reference, _, _, _) ->
                CaseReference.parse reference
                |> Result.toOption
                |> Option.map ConfirmationTarget.CaseReference
            | OperationBinding.Case(CaseSelector.Id _, _, _, _) -> None
            | OperationBinding.People _ -> Some(ConfirmationTarget.Operation input.OperationId)
            | _ -> invalidOp "Human irreversible commands require their confirmation target."
        | _ -> None

    let validate isInteractive (prepared: PreparedVerb) =
        requiredTarget prepared.Invocation
        |> Option.map ConfirmationTarget.text
        |> Option.bind (fun target ->
            match prepared.Confirmation with
            | Some value when value <> target ->
                Some(UsageError.InvalidChoice("--confirm", value, [ target ]))
            | None when not isInteractive -> Some(UsageError.ConfirmationRequired target)
            | _ -> None)

    let needsReferencePreview invocation =
        match Frames.value Api.operationExecute invocation with
        | Some input when TaskConsequences.ofTask input.Task = Consequence.Irreversible ->
            match input.Envelope.Binding with
            | OperationBinding.Case(CaseSelector.Id _, _, _, _) -> true
            | _ -> false
        | _ -> false

    let needsAttachmentAcknowledgement invocation =
        Frames.value Api.operationExecute invocation
        |> Option.exists (fun input -> CommandGrammar.attachmentTransfer (TaskId.token input.Task))
