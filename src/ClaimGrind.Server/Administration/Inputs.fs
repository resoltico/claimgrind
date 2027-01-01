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
open ClaimGrind.HostSecurity
open ClaimGrind.RecordFormat

type Command =
    | Initialize of timeZone: string * owner: InitialOwner * skipExisting: bool
    | RecoverOwner of OwnerRecoveryInput
    | EndAccess of AccessSelector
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

[<RequireQualifiedAccess>]
type CommandName =
    | Initialize
    | RecoverOwner
    | EndAccess
    | RotateMasterKey
    | RotateEncryptionGeneration
    | Verify
    | Rebuild
    | RepairAttachment
    | AdmitRestoredInstallation
    | Head
    | Status
    | Maintenance

/// What a completed command has done to the register.
[<RequireQualifiedAccess>]
type CommandEffect =
    | Reads
    | Changes
    /// The command appends to the ledger, so it needs the signing key.
    | ChangesLedger

module Command =
    [<Literal>]
    let ProgramName = "claimgrind-server"

    let effect =
        function
        | Initialize _
        | RecoverOwner _
        | EndAccess _ -> CommandEffect.ChangesLedger
        | RotateMasterKey _
        | RotateEncryptionGeneration _
        | Rebuild _
        | RepairAttachment _
        | AdmitRestoredInstallation _
        | Maintenance _ -> CommandEffect.Changes
        | Verify _
        | Head
        | Status -> CommandEffect.Reads

module Options =
    let private valued flag value = { Flag = flag; Value = Some value }
    let ownerIssuer = valued "--owner-issuer" "URL"
    let ownerSubject = valued "--owner-subject" "SUBJECT"
    let ownerName = valued "--owner-name" "NAME"
    let ownerContact = valued "--owner-contact" "TEXT"
    let ownerRole = valued "--owner-role" "ROLE"

    let skipExisting =
        {
            Flag = "--skip-existing"
            Value = None
        }

    let actorId = valued "--actor-id" "ID"
    let issuer = valued "--issuer" "URL"
    let subject = valued "--subject" "SUBJECT"
    let newKeyFile = valued "--new-key-file" "FILE"
    let checkpoint = valued "--checkpoint" "FILE"
    let pauseGeneration = valued "--pause-generation" "GENERATION"
    let pauseId = valued "--pause-id" "PAUSE_ID"
    let caseId = valued "--case-id" "ID"
    let blobId = valued "--blob-id" "ID"
    let payloadFile = valued "--payload-file" "FILE"

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CommandName =
    let vocabulary =
        Vocabulary.ofUnion<CommandName> "command" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary

    let token name =
        Vocabulary.token vocabulary name
        |> _.ToLowerInvariant()
        |> fun value -> value.Replace('_', '-')

    let forms name : CommandForm list =
        let options items : CommandForm = { Operands = []; Options = items }
        let required = List.map (fun option -> Presence.Required, option)
        let pause = [ Options.pauseGeneration; Options.pauseId ]

        match name with
        | CommandName.Initialize ->
            [
                {
                    Operands = [ Operand.Value "TIME_ZONE" ]
                    Options =
                        required [ Options.ownerIssuer; Options.ownerSubject; Options.ownerName ]
                        @ [
                            Presence.Optional, Options.ownerContact
                            Presence.Repeatable, Options.ownerRole
                            Presence.Optional, Options.skipExisting
                        ]
                }
            ]
        | CommandName.RecoverOwner ->
            [
                options (
                    required [ Options.ownerIssuer; Options.ownerSubject ]
                    @ [ Presence.Optional, Options.ownerName; Presence.Optional, Options.actorId ]
                )
            ]
        | CommandName.EndAccess ->
            [
                options (required [ Options.actorId ])
                options (required [ Options.issuer; Options.subject ])
            ]
        | CommandName.RotateMasterKey -> [ options (required [ Options.newKeyFile ]) ]
        | CommandName.RotateEncryptionGeneration -> [ options (required pause) ]
        | CommandName.Verify -> [ options [ Presence.Optional, Options.checkpoint ] ]
        | CommandName.Rebuild
        | CommandName.AdmitRestoredInstallation ->
            [ options (required (Options.checkpoint :: pause)) ]
        | CommandName.RepairAttachment ->
            [
                options (
                    required (
                        Options.checkpoint :: pause
                        @ [ Options.caseId; Options.blobId; Options.payloadFile ]
                    )
                )
            ]
        | CommandName.Maintenance ->
            let change keyword values : CommandForm =
                {
                    Operands = Operand.Keyword keyword :: List.map Operand.Value values
                    Options = []
                }

            [
                change "acquire" [ "GENERATION"; "PAUSE_ID" ]
                change "resume" [ "GENERATION"; "PAUSE_ID" ]
                change "takeover" [ "GENERATION"; "PAUSE_ID"; "NEW_PAUSE_ID" ]
            ]
        | CommandName.Head
        | CommandName.Status -> [ options [] ]

    let synopsis name =
        [ Command.ProgramName; token name; CommandForm.synopsis (forms name) ]
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat " "

[<RequireQualifiedAccess>]
type CommandInputFailure =
    | Usage of UsageFrame
    | Operator of OperatorFault

type private CommandParseFailure =
    | UsageProblem of UsageError
    | OperatorProblem of OperatorFault

[<RequireQualifiedAccess>]
type AdministrationSetting =
    | ConnectionFile
    | DataKeyFile
    | LedgerKeyFile
    | WitnessConnectionFile
    | RestoreTransition
    | RestoreHistoryFile

module AdministrationSettings =
    let entries =
        [
            AdministrationSetting.ConnectionFile,
            "CLAIMGRIND_ADMIN_CONNECTION_FILE",
            "Provide a private administration connection file."
            AdministrationSetting.DataKeyFile,
            ClaimGrind.Server.WebSettings.token ClaimGrind.Server.WebSetting.DataKeyFile,
            "Provide the private installation data key file."
            AdministrationSetting.LedgerKeyFile,
            ClaimGrind.Server.WebSettings.token ClaimGrind.Server.WebSetting.LedgerKeyFile,
            "Provide the private ledger signing key file for commands that append to the ledger."
            AdministrationSetting.WitnessConnectionFile,
            "CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE",
            "Provide a private recovery witness connection file for witness operations."
            AdministrationSetting.RestoreTransition,
            "CLAIMGRIND_RESTORE_TRANSITION",
            "Provide the restore transition UUID when admitting a restored installation, or verifying it."
            AdministrationSetting.RestoreHistoryFile,
            "CLAIMGRIND_RESTORE_HISTORY_FILE",
            "Provide the history file when the restore changes the recovery history."
        ]

    let private entry setting =
        entries |> List.find (fun (item, _, _) -> item = setting)

    let read setting =
        let _, token, _ = entry setting
        Environment.GetEnvironmentVariable(token) |> Option.ofObj

    let diagnosis setting =
        let _, token, guidance = entry setting
        token, guidance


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

    /// The value itself is left out: the reply repeats nothing that was submitted.
    let private refused name =
        Error(UsageProblem(UsageError.InvalidValue(name, "")))

    let private identifier create name (raw: string) =
        match Guid.TryParseExact(raw, "D") with
        | true, value ->
            match create value with
            | Some id -> Ok id
            | None -> refused name
        | _ -> refused name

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

    let private ownerRoles given =
        let folder roles raw =
            roles
            |> Result.bind (fun roles ->
                match Role.parse raw with
                | Some role when
                    List.contains role ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles
                    && not (List.contains role roles)
                    ->
                    Ok(role :: roles)
                | _ ->
                    let allowed =
                        ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles |> List.map Role.token

                    Error(
                        UsageProblem(UsageError.InvalidChoice(Options.ownerRole.Flag, "", allowed))
                    ))

        GivenArguments.values Options.ownerRole given
        |> List.fold folder (Ok [])
        |> Result.map List.rev

    let private initialize zone given =
        ownerRoles given
        |> Result.bind (fun roles ->
            let profile =
                {
                    ActorProfileInput.DisplayName = GivenArguments.value Options.ownerName given
                    DigestEmail = None
                    Contact = GivenArguments.tryValue Options.ownerContact given
                }

            ownerPrincipal
                (GivenArguments.value Options.ownerIssuer given)
                (GivenArguments.value Options.ownerSubject given)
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
                            GivenArguments.has Options.skipExisting given
                        )
                    )
                | Error _ -> Error(OperatorProblem OperatorFault.InitialOwnerInvalid)))

    let private actor given =
        match GivenArguments.tryValue Options.actorId given with
        | None -> Ok None
        | Some raw -> identifier ActorId.create Options.actorId.Flag raw |> Result.map Some

    let private recoverOwner given =
        ownerPrincipal
            (GivenArguments.value Options.ownerIssuer given)
            (GivenArguments.value Options.ownerSubject given)
        |> Result.bind (fun principal ->
            actor given
            |> Result.map (fun actor ->
                RecoverOwner
                    {
                        Principal = principal
                        ActorId = actor
                        Name = GivenArguments.tryValue Options.ownerName given
                    }))

    let private endAccess given =
        actor given
        |> Result.bind (function
            | Some id -> Ok(EndAccess(AccessSelector.Person id))
            | None ->
                let issuer = GivenArguments.value Options.issuer given

                match
                    PrincipalKey.issuerProblem issuer,
                    PrincipalKey.human issuer (GivenArguments.value Options.subject given)
                with
                | Some _, _ -> refused Options.issuer.Flag
                | None, Error _ -> refused Options.subject.Flag
                | None, Ok principal -> Ok(EndAccess(AccessSelector.SignInIdentity principal)))

    let private generation name (raw: string) =
        match Int64.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value when value >= 0L && value <= SafeInteger.Maximum -> Ok value
        | _ -> refused name

    let private pauseId =
        identifier (fun value -> if value = Guid.Empty then None else Some value)

    let private pause generationName generationText idName idText =
        generation generationName generationText
        |> Result.bind (fun generation ->
            pauseId idName idText
            |> Result.bind (fun id ->
                match MaintenanceHandle.create generation id with
                | Some handle -> Ok handle
                | None -> refused generationName))

    let private maintenance operands =
        let active generation id =
            pause "GENERATION" generation "PAUSE_ID" id

        match operands with
        | [ "acquire"; expected; id ] ->
            generation "GENERATION" expected
            |> Result.bind (fun expected ->
                pauseId "PAUSE_ID" id
                |> Result.map (fun id -> MaintenanceChange.Acquire(expected, id)))
        | [ "resume"; generation; id ] ->
            active generation id |> Result.map MaintenanceChange.Resume
        | [ "takeover"; generation; id; replacement ] ->
            active generation id
            |> Result.bind (fun handle ->
                pauseId "NEW_PAUSE_ID" replacement
                |> Result.map (fun replacement -> MaintenanceChange.Takeover(handle, replacement)))
        | _ -> invalidOp "The declared forms admit no other operands."
        |> Result.map Maintenance

    let private pausedAt given =
        pause
            Options.pauseGeneration.Flag
            (GivenArguments.value Options.pauseGeneration given)
            Options.pauseId.Flag
            (GivenArguments.value Options.pauseId given)

    let private checkpointed given =
        pausedAt given
        |> Result.bind (fun handle ->
            checkpoint (GivenArguments.value Options.checkpoint given)
            |> Result.map (fun checkpoint -> checkpoint, handle))

    let private repairAttachment given =
        identifier CaseId.create Options.caseId.Flag (GivenArguments.value Options.caseId given)
        |> Result.bind (fun caseId ->
            identifier
                AttachmentId.create
                Options.blobId.Flag
                (GivenArguments.value Options.blobId given)
            |> Result.bind (fun blob ->
                checkpointed given
                |> Result.map (fun admission ->
                    RepairAttachment(
                        admission,
                        caseId,
                        blob,
                        GivenArguments.value Options.payloadFile given
                    ))))

    let private interpret name given =
        match name with
        | CommandName.Initialize -> initialize (List.exactlyOne given.Operands) given
        | CommandName.RecoverOwner -> recoverOwner given
        | CommandName.EndAccess -> endAccess given
        | CommandName.RotateMasterKey ->
            Ok(RotateMasterKey(GivenArguments.value Options.newKeyFile given))
        | CommandName.RotateEncryptionGeneration ->
            pausedAt given |> Result.map RotateEncryptionGeneration
        | CommandName.Verify ->
            match GivenArguments.tryValue Options.checkpoint given with
            | None -> Ok(Verify None)
            | Some path -> checkpoint path |> Result.map (Some >> Verify)
        | CommandName.Rebuild -> checkpointed given |> Result.map Rebuild
        | CommandName.RepairAttachment -> repairAttachment given
        | CommandName.AdmitRestoredInstallation ->
            checkpointed given |> Result.map AdmitRestoredInstallation
        | CommandName.Head -> Ok Head
        | CommandName.Status -> Ok Status
        | CommandName.Maintenance -> maintenance given.Operands

    let command name arguments =
        CommandForm.parse (CommandName.forms name) arguments
        |> Result.mapError UsageProblem
        |> Result.bind (interpret name)
        |> Result.mapError (function
            | OperatorProblem fault -> CommandInputFailure.Operator fault
            | UsageProblem issue ->
                CommandInputFailure.Usage
                    {
                        Issue = issue
                        Usage = [ CommandName.synopsis name ]
                    })

    let private connectionAt setting =
        match AdministrationSettings.read setting with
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

    let private configured setting fault =
        fault, AdministrationSettings.diagnosis setting

    let connection () =
        let setting = AdministrationSetting.ConnectionFile
        connectionAt setting |> Result.mapError (configured setting)

    let witnessConnection () =
        let setting = AdministrationSetting.WitnessConnectionFile

        match AdministrationSettings.read setting with
        | None -> Ok None
        | Some path when String.IsNullOrWhiteSpace(path) -> Ok None
        | Some _ -> connectionAt setting |> Result.map Some |> Result.mapError (configured setting)

    /// The restore transition the operator named, if any; a malformed value is refused.
    let namedTransition () =
        let transitionSetting = AdministrationSetting.RestoreTransition

        match AdministrationSettings.read transitionSetting with
        | None -> Ok None
        | Some text ->
            match Guid.TryParseExact(text, "D") with
            | true, id when id <> Guid.Empty && id.ToString("D") = text -> Ok(Some id)
            | _ -> Error(configured transitionSetting OperatorFault.InvocationInvalid)

    let restoreWitness () =
        let transitionSetting = AdministrationSetting.RestoreTransition

        let transition =
            match namedTransition () with
            | Ok(Some id) -> Ok id
            | Ok None -> Error(configured transitionSetting OperatorFault.InvocationInvalid)
            | Error fault -> Error fault

        let historySetting = AdministrationSetting.RestoreHistoryFile

        let history =
            match AdministrationSettings.read historySetting with
            | None -> Ok None
            | Some path ->
                match PrivateFile.read 65536 path with
                | Error _ -> Error(configured historySetting OperatorFault.ConnectionFileRefused)
                | Ok bytes ->
                    try
                        try
                            Ok(
                                Some(
                                    System.IO.Path.GetFileName path,
                                    UTF8Encoding(false, true).GetString bytes
                                )
                            )
                        with :? DecoderFallbackException ->
                            Error(configured historySetting OperatorFault.ConnectionFileInvalid)
                    finally
                        CryptographicOperations.ZeroMemory bytes

        match witnessConnection (), transition, history with
        | Ok(Some connection), Ok transition, Ok history -> Ok(connection, transition, history)
        | Error fault, _, _
        | _, Error fault, _
        | _, _, Error fault -> Error fault
        | Ok None, _, _ ->
            Error(
                configured
                    AdministrationSetting.WitnessConnectionFile
                    OperatorFault.ConnectionFileRequired
            )

    let private keyFile path =
        ClaimGrind.Server.MasterKeyFile.read path
        |> Option.map Ok
        |> Option.defaultValue (Error OperatorFault.DataKeyFileInvalid)

    let replacementKey path =
        keyFile path
        |> Result.mapError (fun fault ->
            fault,
            (Options.newKeyFile.Flag, "Provide a private file containing the replacement data key."))

    /// Only commands that append to the ledger read the signing key.
    let ledgerKey required =
        let setting = AdministrationSetting.LedgerKeyFile

        match AdministrationSettings.read setting with
        | Some path when not (String.IsNullOrWhiteSpace path) ->
            ClaimGrind.Server.LedgerKeyFile.read path
            |> Option.map (Some >> Ok)
            |> Option.defaultValue (Error(configured setting OperatorFault.LedgerKeyFileInvalid))
        | _ when required -> Error(configured setting OperatorFault.LedgerKeyFileRequired)
        | _ -> Ok None

    let masterKey () =
        let setting = AdministrationSetting.DataKeyFile

        match AdministrationSettings.read setting with
        | Some path when not (String.IsNullOrWhiteSpace path) ->
            keyFile path |> Result.mapError (configured setting)
        | _ -> Error(configured setting OperatorFault.DataKeyFileRequired)
