namespace ClaimGrind.Server.Administration

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Globalization
open System.Text
open ClaimGrind.Json
open System.Security.Cryptography
open ClaimGrind.Application
open ClaimGrind.Application
open ClaimGrind.HostSecurity
open ClaimGrind.RecordFormat

type Command =
    | Initialize of timeZone: string * owner: InitialOwner * skipExisting: bool
    | RecoverOwner of OwnerRecoveryInput
    | RotateMasterKey of newKeyFile: string
    | RotateEncryptionGeneration of MaintenanceHandle
    | Verify of InstallationCheckpoint option
    | Rebuild of InstallationCheckpoint * MaintenanceHandle
    | RepairAttachment of
        (InstallationCheckpoint * MaintenanceHandle) *
        CaseId *
        AttachmentId *
        string
    | AdmitRestoredInstallation of InstallationCheckpoint * MaintenanceHandle
    | Head
    | Status
    | Maintenance of MaintenanceChange
    | Help
    | Version

[<RequireQualifiedAccess>]
type CommandName =
    | Initialize
    | RecoverOwner
    | RotateMasterKey
    | RotateEncryptionGeneration
    | Verify
    | Rebuild
    | RepairAttachment
    | AdmitRestoredInstallation
    | Head
    | Status
    | Maintenance
    | Help
    | Version

module Command =
    [<Literal>]
    let ProgramName = "claimgrind-server"

    let supportedExitCodes =
        [
            ExitCode.Success
            ExitCode.Rejected
            ExitCode.Failed
            ExitCode.OutcomeUnknown
            ExitCode.Diverged
            ExitCode.Usage
        ]

    let name =
        function
        | Initialize _ -> CommandName.Initialize
        | RecoverOwner _ -> CommandName.RecoverOwner
        | RotateMasterKey _ -> CommandName.RotateMasterKey
        | RotateEncryptionGeneration _ -> CommandName.RotateEncryptionGeneration
        | Verify _ -> CommandName.Verify
        | Rebuild _ -> CommandName.Rebuild
        | RepairAttachment _ -> CommandName.RepairAttachment
        | AdmitRestoredInstallation _ -> CommandName.AdmitRestoredInstallation
        | Head -> CommandName.Head
        | Status -> CommandName.Status
        | Maintenance _ -> CommandName.Maintenance
        | Help -> CommandName.Help
        | Version -> CommandName.Version

[<RequireQualifiedAccess>]
type CommandArgument =
    | Operand of string
    | Optional of flag: string * value: string
    | Switch of flag: string

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CommandName =
    let vocabulary =
        Vocabulary.ofUnion<CommandName> "command" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary

    let token name =
        Vocabulary.token vocabulary name
        |> _.ToLowerInvariant()
        |> fun value -> value.Replace('_', '-')

    let parse value =
        all |> List.tryFind (fun name -> token name = value)

    let arguments =
        function
        | CommandName.Initialize ->
            [
                CommandArgument.Operand "TIME_ZONE"
                CommandArgument.Operand "--owner-issuer URL"
                CommandArgument.Operand "--owner-subject SUBJECT"
                CommandArgument.Operand "--owner-name NAME"
                CommandArgument.Optional("--owner-contact", "TEXT")
                CommandArgument.Optional("--owner-role", "ROLE")
                CommandArgument.Switch "--skip-existing"
            ]
        | CommandName.RecoverOwner ->
            [
                CommandArgument.Operand "--owner-issuer URL"
                CommandArgument.Operand "--owner-subject SUBJECT"
                CommandArgument.Optional("--owner-name", "NAME")
                CommandArgument.Optional("--actor-id", "ID")
            ]
        | CommandName.RotateMasterKey -> [ CommandArgument.Operand "--new-key-file FILE" ]
        | CommandName.RotateEncryptionGeneration ->
            [ CommandArgument.Operand "--pause-generation GENERATION --pause-id PAUSE_ID" ]
        | CommandName.Verify -> [ CommandArgument.Optional("--checkpoint", "FILE") ]
        | CommandName.Rebuild ->
            [
                CommandArgument.Operand
                    "--checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID"
            ]
        | CommandName.RepairAttachment ->
            [
                CommandArgument.Operand
                    "--checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID --case-id ID --blob-id ID --payload-file FILE"
            ]
        | CommandName.Maintenance ->
            [
                CommandArgument.Operand
                    "acquire GENERATION PAUSE_ID | resume GENERATION PAUSE_ID | takeover GENERATION PAUSE_ID NEW_PAUSE_ID"
            ]
        | CommandName.AdmitRestoredInstallation ->
            [
                CommandArgument.Operand
                    "--checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID"
            ]
        | CommandName.Head
        | CommandName.Status
        | CommandName.Help -> []
        | CommandName.Version -> [ CommandArgument.Switch "--json" ]

    let synopsis name =
        let argument =
            function
            | CommandArgument.Operand value -> value
            | CommandArgument.Optional(flag, value) -> "[" + flag + " " + value + "]"
            | CommandArgument.Switch flag -> "[" + flag + "]"

        String.concat
            " "
            (Command.ProgramName :: token name :: (arguments name |> List.map argument))

[<RequireQualifiedAccess>]
type CommandInputFailure =
    | Usage of UsageFrame
    | Operator of OperatorFault

type private CommandParseFailure =
    | UsageProblem of UsageError
    | OperatorProblem of OperatorFault

module Inputs =
    let private checkpoint path =
        match PrivateFile.read CheckpointRecord.MaximumBytes path with
        | Error _ -> Error(OperatorProblem OperatorFault.CheckpointFileRefused)
        | Ok bytes ->
            try
                CheckpointRecord.decode bytes
                |> Result.mapError (fun _ -> OperatorProblem OperatorFault.CheckpointInvalid)
            finally
                CryptographicOperations.ZeroMemory bytes

    let private noArguments command arguments =
        if List.isEmpty arguments then
            Ok command
        else
            Error(UsageError.NotApplicable("arguments", "command"))

    let private ownerPrincipal issuer subject =
        match PrincipalKey.issuerProblem issuer with
        | Some problem ->
            (match problem with
             | IssuerProblem.Required -> OperatorFault.OwnerIssuerRequired
             | IssuerProblem.TooLong -> OperatorFault.OwnerIssuerTooLong
             | IssuerProblem.InvalidCharacters -> OperatorFault.OwnerIssuerInvalidCharacters
             | IssuerProblem.AbsoluteHttpsRequired -> OperatorFault.OwnerIssuerAbsoluteHttpsRequired
             | IssuerProblem.UserInformationQueryOrFragment ->
                 OperatorFault.OwnerIssuerUserInformationQueryOrFragment
             | IssuerProblem.OriginSlashRequired -> OperatorFault.OwnerIssuerOriginSlashRequired
             | IssuerProblem.NonCanonical -> OperatorFault.OwnerIssuerNonCanonical)
            |> OperatorProblem
            |> Error
        | None ->
            PrincipalKey.human issuer subject
            |> Result.mapError (fun _ -> OperatorProblem OperatorFault.OwnerSignInIdInvalid)

    let private ownerValueFlags =
        [ "--owner-issuer"; "--owner-subject"; "--owner-name"; "--owner-contact" ]

    let private initialize arguments =
        let rec options values roles skipExisting =
            function
            | [] -> Ok(values, List.rev roles, skipExisting)
            | "--skip-existing" :: _ when skipExisting ->
                Error(UsageError.DuplicateOption "--skip-existing")
            | "--skip-existing" :: rest -> options values roles true rest
            | "--owner-role" :: raw :: rest ->
                match Role.parse raw with
                | Some role when
                    List.contains role ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles
                    && not (List.contains role roles)
                    ->
                    options values (role :: roles) skipExisting rest
                | _ ->
                    Error(
                        UsageError.InvalidChoice(
                            "--owner-role",
                            raw,
                            ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles
                            |> List.map Role.token
                        )
                    )
            | flag :: raw :: rest when List.contains flag ownerValueFlags ->
                if raw.StartsWith("--", StringComparison.Ordinal) then
                    Error(UsageError.MissingValue flag)
                elif Map.containsKey flag values then
                    Error(UsageError.DuplicateOption flag)
                else
                    options (Map.add flag raw values) roles skipExisting rest
            | [ flag ] when flag = "--owner-role" || List.contains flag ownerValueFlags ->
                Error(UsageError.MissingValue flag)
            | flag :: _ -> Error(UsageError.UnknownOption(flag, None))

        match arguments with
        | [] -> Error(UsageProblem(UsageError.MissingOperand "TIME_ZONE"))
        | zone :: flags ->
            options Map.empty [] false flags
            |> Result.mapError UsageProblem
            |> Result.bind (fun (values, roles, skipExisting) ->
                match
                    [ "--owner-issuer"; "--owner-subject"; "--owner-name" ]
                    |> List.tryFind (fun flag -> not (Map.containsKey flag values))
                with
                | Some flag -> Error(UsageProblem(UsageError.MissingOption flag))
                | None ->
                    let profile =
                        {
                            ActorProfileInput.DisplayName = values["--owner-name"]
                            DigestEmail = None
                            Contact = Map.tryFind "--owner-contact" values
                        }

                    ownerPrincipal values["--owner-issuer"] values["--owner-subject"]
                    |> Result.bind (fun principal ->
                        match ActorProfile.parse profile with
                        | Ok _ ->
                            Ok(
                                Initialize(
                                    zone,
                                    {
                                        Principal = principal
                                        Profile = profile
                                        Roles = roles
                                    },
                                    skipExisting
                                )
                            )
                        | Error _ -> Error(OperatorProblem OperatorFault.InitialOwnerInvalid)))

    let private recoverOwner arguments =
        let allowed = [ "--owner-issuer"; "--owner-subject"; "--owner-name"; "--actor-id" ]

        let rec options values =
            function
            | [] -> Ok values
            | flag :: raw :: rest when List.contains flag allowed ->
                if raw.StartsWith("--", StringComparison.Ordinal) then
                    Error(UsageError.MissingValue flag)
                elif Map.containsKey flag values then
                    Error(UsageError.DuplicateOption flag)
                else
                    options (Map.add flag raw values) rest
            | [ flag ] when List.contains flag allowed -> Error(UsageError.MissingValue flag)
            | flag :: _ -> Error(UsageError.UnknownOption(flag, None))

        options Map.empty arguments
        |> Result.mapError UsageProblem
        |> Result.bind (fun values ->
            match Map.tryFind "--owner-issuer" values, Map.tryFind "--owner-subject" values with
            | None, _ -> Error(UsageProblem(UsageError.MissingOption "--owner-issuer"))
            | _, None -> Error(UsageProblem(UsageError.MissingOption "--owner-subject"))
            | Some issuer, Some subject ->
                ownerPrincipal issuer subject
                |> Result.bind (fun principal ->
                    let actor =
                        Map.tryFind "--actor-id" values
                        |> Option.map (fun raw ->
                            match Guid.TryParseExact(raw, "D") with
                            | true, value -> ActorId.create value
                            | _ -> None)

                    match actor with
                    | None
                    | Some(Some _) ->
                        Ok(
                            RecoverOwner
                                {
                                    Principal = principal
                                    ActorId = Option.flatten actor
                                    Name = Map.tryFind "--owner-name" values
                                }
                        )
                    | Some None -> Error(OperatorProblem OperatorFault.OwnerRecoveryRefused)))

    let private verify arguments =
        match arguments with
        | [] -> Ok(Verify None)
        | [ "--checkpoint"; path ] -> checkpoint path |> Result.map (Some >> Verify)
        | _ -> Error(UsageProblem(UsageError.NotApplicable("arguments", "command")))

    let private generation (raw: string) =
        match Int64.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value when value >= 0L && value <= SafeInteger.Maximum -> Some value
        | _ -> None

    let private pauseId (raw: string) =
        match Guid.TryParseExact(raw, "D") with
        | true, value when value <> Guid.Empty -> Some value
        | _ -> None

    let private handle generationText idText =
        generation generationText
        |> Option.bind (fun generation ->
            pauseId idText |> Option.bind (MaintenanceHandle.create generation))

    let private maintenance arguments =
        let invalid operand value =
            Error(UsageError.InvalidValue(operand, value))

        let active generationText idText =
            match generation generationText with
            | Some number when number > 0L ->
                match pauseId idText with
                | Some id -> Ok(MaintenanceHandle.create number id |> Option.get)
                | None -> invalid "PAUSE_ID" idText
            | _ -> invalid "GENERATION" generationText

        match arguments with
        | [ "acquire"; expected; id ] ->
            match generation expected, pauseId id with
            | Some expected, Some id -> Ok(Maintenance(MaintenanceChange.Acquire(expected, id)))
            | None, _ -> invalid "GENERATION" expected
            | _, None -> invalid "PAUSE_ID" id
        | [ "resume"; generation; id ] ->
            active generation id |> Result.map (MaintenanceChange.Resume >> Maintenance)
        | [ "takeover"; generation; id; replacement ] ->
            active generation id
            |> Result.bind (fun handle ->
                match pauseId replacement with
                | Some replacement ->
                    Ok(Maintenance(MaintenanceChange.Takeover(handle, replacement)))
                | None -> invalid "NEW_PAUSE_ID" replacement)
        | _ ->
            Error(
                UsageError.MissingOperand
                    "acquire GENERATION PAUSE_ID | resume GENERATION PAUSE_ID | takeover GENERATION PAUSE_ID NEW_PAUSE_ID"
            )

    let private checkpointCommand create arguments =
        match arguments with
        | [ "--checkpoint"; path; "--pause-generation"; generation; "--pause-id"; id ] ->
            match handle generation id with
            | Some handle ->
                checkpoint path |> Result.map (fun checkpoint -> create (checkpoint, handle))
            | None -> Error(UsageProblem(UsageError.InvalidValue("--pause-id", id)))
        | _ ->
            Error(
                UsageProblem(
                    UsageError.MissingOperand
                        "--checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID"
                )
            )

    let private repairAttachment arguments =
        match arguments with
        | [ "--checkpoint"
            path
            "--pause-generation"
            generation
            "--pause-id"
            id
            "--case-id"
            caseId
            "--blob-id"
            blobId
            "--payload-file"
            file ] ->
            match Guid.TryParseExact(caseId, "D"), Guid.TryParseExact(blobId, "D") with
            | (true, family), (true, blob) ->
                match CaseId.create family, AttachmentId.create blob with
                | Some family, Some blob ->
                    checkpointCommand
                        (fun admission -> RepairAttachment(admission, family, blob, file))
                        [ "--checkpoint"; path; "--pause-generation"; generation; "--pause-id"; id ]
                | _ -> Error(UsageProblem(UsageError.InvalidValue("--case-id/--blob-id", "")))
            | _ -> Error(UsageProblem(UsageError.InvalidValue("--case-id/--blob-id", "")))
        | _ -> Error(UsageProblem(UsageError.NotApplicable("arguments", "repair-attachment")))

    let private parse name arguments =
        let usage result = Result.mapError UsageProblem result

        match name with
        | CommandName.Help -> noArguments Help arguments |> usage
        | CommandName.Version when arguments = [ "--json" ] -> Ok Version
        | CommandName.Version -> noArguments Version arguments |> usage
        | CommandName.Initialize -> initialize arguments
        | CommandName.RecoverOwner -> recoverOwner arguments
        | CommandName.RotateMasterKey ->
            match arguments with
            | [ "--new-key-file"; path ] -> Ok(RotateMasterKey path)
            | _ -> Error(UsageProblem(UsageError.MissingOperand "--new-key-file FILE"))
        | CommandName.RotateEncryptionGeneration ->
            match arguments with
            | [ "--pause-generation"; generation; "--pause-id"; id ] ->
                handle generation id
                |> Option.map (RotateEncryptionGeneration >> Ok)
                |> Option.defaultValue (
                    Error(
                        UsageProblem(UsageError.InvalidValue("--pause-generation/--pause-id", ""))
                    )
                )
            | _ ->
                Error(
                    UsageProblem(
                        UsageError.MissingOperand
                            "--pause-generation GENERATION --pause-id PAUSE_ID"
                    )
                )
        | CommandName.Head -> noArguments Head arguments |> usage
        | CommandName.Status -> noArguments Status arguments |> usage
        | CommandName.Maintenance -> maintenance arguments |> usage
        | CommandName.Verify -> verify arguments
        | CommandName.Rebuild -> checkpointCommand Rebuild arguments
        | CommandName.RepairAttachment -> repairAttachment arguments
        | CommandName.AdmitRestoredInstallation ->
            checkpointCommand AdmitRestoredInstallation arguments

    let command arguments =
        match arguments with
        | [] ->
            Error(
                CommandInputFailure.Usage
                    {
                        Issue = UsageError.MissingOperand "COMMAND"
                        Usage =
                            "claimgrind-server serve"
                            :: (CommandName.all |> List.map CommandName.synopsis)
                    }
            )
        | first :: rest ->
            match CommandName.parse first with
            | None ->
                Error(
                    CommandInputFailure.Usage
                        {
                            Issue = UsageError.UnknownCommand(first, [])
                            Usage = [ "claimgrind-server help" ]
                        }
                )
            | Some name ->
                parse name rest
                |> Result.mapError (function
                    | OperatorProblem fault -> CommandInputFailure.Operator fault
                    | UsageProblem(UsageError.InvalidValue _ | UsageError.InvalidChoice _) when
                        name = CommandName.Initialize
                        ->
                        CommandInputFailure.Operator OperatorFault.InitialOwnerInvalid
                    | UsageProblem(UsageError.UnknownOption _ | UsageError.ExtraOperand _ | UsageError.UnknownTopic _) ->
                        CommandInputFailure.Operator OperatorFault.InvocationInvalid
                    | UsageProblem issue ->
                        CommandInputFailure.Usage
                            {
                                Issue = issue
                                Usage = [ CommandName.synopsis name ]
                            })

    let private connectionAt setting =
        match Environment.GetEnvironmentVariable setting |> Option.ofObj with
        | None -> Error OperatorFault.ConnectionFileRequired
        | Some path when String.IsNullOrWhiteSpace path ->
            Error OperatorFault.ConnectionFileRequired
        | Some path ->
            match PrivateFile.read 16384 path with
            | Error _ -> Error OperatorFault.ConnectionFileRefused
            | Ok bytes ->
                try
                    try
                        let value = UTF8Encoding(false, true).GetString(bytes).Trim()

                        if String.IsNullOrWhiteSpace value then
                            Error OperatorFault.ConnectionFileInvalid
                        else
                            Ok value
                    with :? DecoderFallbackException ->
                        Error OperatorFault.ConnectionFileInvalid
                finally
                    CryptographicOperations.ZeroMemory bytes

    let connection () =
        connectionAt "CLAIMGRIND_ADMIN_CONNECTION_FILE"

    let witnessConnection () =
        let setting = "CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE"

        if String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable setting) then
            Ok None
        else
            connectionAt setting |> Result.map Some

    let restoreWitness () =
        let transition =
            Environment.GetEnvironmentVariable "CLAIMGRIND_RESTORE_TRANSITION"
            |> Option.ofObj
            |> Option.bind (fun text ->
                match Guid.TryParseExact(text, "D") with
                | true, id when id <> Guid.Empty && id.ToString("D") = text -> Some id
                | _ -> None)

        let history =
            match
                Environment.GetEnvironmentVariable "CLAIMGRIND_RESTORE_HISTORY_FILE"
                |> Option.ofObj
            with
            | None -> Ok None
            | Some path ->
                match PrivateFile.read 65536 path with
                | Error _ -> Error OperatorFault.ConnectionFileRefused
                | Ok bytes ->
                    try
                        Ok(
                            Some(
                                System.IO.Path.GetFileName path,
                                UTF8Encoding(false, true).GetString bytes
                            )
                        )
                    with :? DecoderFallbackException ->
                        Error OperatorFault.ConnectionFileInvalid

        match witnessConnection (), transition, history with
        | Ok(Some connection), Some transition, Ok history -> Ok(connection, transition, history)
        | Error fault, _, _
        | _, _, Error fault -> Error fault
        | _ -> Error OperatorFault.ConnectionFileRequired

    let keyFile path =
        ClaimGrind.Server.MasterKeyFile.read path
        |> Option.map Ok
        |> Option.defaultValue (Error OperatorFault.DataKeyFileInvalid)

    let masterKey () =
        Environment.GetEnvironmentVariable ClaimGrind.Server.MasterKeyFile.setting
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.map keyFile
        |> Option.defaultValue (Error OperatorFault.DataKeyFileRequired)
