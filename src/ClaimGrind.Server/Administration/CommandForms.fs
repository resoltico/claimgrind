namespace ClaimGrind.Server.Administration

open System
open ClaimGrind.CommandLine

[<RequireQualifiedAccess>]
type Operand =
    | Keyword of string
    | Value of name: string

/// An option of the administration commands; one without a value name is a switch.
type CommandOption = { Flag: string; Value: string option }

[<RequireQualifiedAccess>]
type Presence =
    | Required
    | Optional
    | Repeatable

/// One way to write a command. A command with several forms accepts exactly one of them.
type CommandForm =
    {
        Operands: Operand list
        Options: (Presence * CommandOption) list
    }

/// What was written, in the order it was written; the options may stand anywhere.
type GivenArguments =
    {
        Operands: string list
        Options: (CommandOption * string) list
    }

module GivenArguments =
    let values option given =
        given.Options
        |> List.choose (fun (item, value) -> if item = option then Some value else None)

    let tryValue option given = values option given |> List.tryHead

    let has option given = tryValue option given |> Option.isSome

    /// Only for an option that the command's form requires.
    let value option given =
        tryValue option given
        |> Option.defaultWith (fun () ->
            invalidOp $"{option.Flag} is not required by the command's form.")

/// Reads arguments against the declared forms. A refusal names what is declared and never repeats
/// what was submitted, which may be a secret in the wrong place.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CommandForm =
    let private operandText =
        function
        | Operand.Keyword text
        | Operand.Value text -> text

    let private optionText (presence, option) =
        let text =
            match option.Value with
            | Some value -> option.Flag + " " + value
            | None -> option.Flag

        match presence with
        | Presence.Required -> text
        | Presence.Optional -> "[" + text + "]"
        | Presence.Repeatable -> "[" + text + "]..."

    let synopsis (forms: CommandForm list) =
        forms
        |> List.map (fun form ->
            (form.Operands |> List.map operandText) @ (form.Options |> List.map optionText)
            |> String.concat " ")
        |> String.concat " | "

    let private isFlag (token: string) =
        token.StartsWith("--", StringComparison.Ordinal)

    let private notDeclared = UsageError.NotApplicable("arguments", "command")

    let private read (forms: CommandForm list) arguments =
        let declared = forms |> List.collect _.Options

        let rec next (given: GivenArguments) =
            function
            | [] ->
                Ok
                    {
                        Operands = List.rev given.Operands
                        Options = List.rev given.Options
                    }
            | token :: rest when isFlag token ->
                match declared |> List.tryFind (fun (_, option) -> option.Flag = token) with
                | None -> Error notDeclared
                | Some(presence, option) when
                    presence <> Presence.Repeatable && GivenArguments.has option given
                    ->
                    Error(UsageError.DuplicateOption option.Flag)
                | Some(_, option) ->
                    let accept value rest =
                        next
                            { given with
                                Options = (option, value) :: given.Options
                            }
                            rest

                    match option.Value, rest with
                    | None, _ -> accept "" rest
                    | Some _, value :: rest when not (isFlag value) -> accept value rest
                    | Some _, _ -> Error(UsageError.MissingValue option.Flag)
            | operand :: rest ->
                next
                    { given with
                        Operands = operand :: given.Operands
                    }
                    rest

        next { Operands = []; Options = [] } arguments

    let private declares (form: CommandForm) option =
        form.Options |> List.exists (fun (_, item) -> item = option)

    let private beginsWith operands (form: CommandForm) =
        List.length operands <= List.length form.Operands
        && List.forall2
            (fun given declared ->
                match declared with
                | Operand.Keyword text -> given = text
                | Operand.Value _ -> true)
            operands
            (List.truncate (List.length operands) form.Operands)

    let private missing given (form: CommandForm) =
        match form.Operands |> List.skip (List.length given.Operands) with
        | operand :: _ -> Some(UsageError.MissingOperand(operandText operand))
        | [] ->
            form.Options
            |> List.tryPick (fun (presence, option) ->
                if presence = Presence.Required && not (GivenArguments.has option given) then
                    Some(UsageError.MissingOption option.Flag)
                else
                    None)

    let parse (forms: CommandForm list) arguments =
        read forms arguments
        |> Result.bind (fun given ->
            let options = given.Options |> List.map fst
            let alternatives = UsageError.MissingOperand(synopsis forms)

            match forms |> List.filter (fun form -> options |> List.forall (declares form)) with
            | [] ->
                // Every option is declared, so two of them belong to different forms.
                let first = List.head options
                let form = forms |> List.find (fun form -> declares form first)
                let other = options |> List.find (declares form >> not)
                Error(UsageError.NotApplicable(other.Flag, first.Flag))
            | admitted ->
                match admitted |> List.filter (beginsWith given.Operands), forms with
                | [], [ _ ] -> Error notDeclared
                | [], _ -> Error alternatives
                | [ form ], _ ->
                    match missing given form with
                    | Some problem -> Error problem
                    | None -> Ok given
                | several, _ ->
                    if several |> List.exists (missing given >> Option.isNone) then
                        Ok given
                    else
                        Error alternatives)
