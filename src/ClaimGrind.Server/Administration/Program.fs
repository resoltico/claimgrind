module ClaimGrind.Server.Administration.Program

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.HostSecurity

let run name synopsis arguments =
    use log = new ClaimGrind.Server.BoundedLog(TimeProvider.System, Console.Error)
    use _diagnostics = ClaimGrind.Server.StorageFailureLog.attach log
    use _correlation = ClaimGrind.Application.Runtime.correlate (Guid.NewGuid())
    use lifetime = new ClaimGrind.Server.ProcessLifetime()

    let bytes, code, deliveryUnknown =
        try
            BuildIdentity.requireCompatibleAssembly typeof<Administration>.Assembly

            match Inputs.command name synopsis arguments with
            | Error(CommandInputFailure.Usage usage) ->
                let bytes, code = Replies.usage usage in bytes, code, false
            | Error(CommandInputFailure.Operator fault) ->
                let bytes, code = Replies.operatorFault fault in bytes, code, false
            | Ok command ->
                let bytes, code =
                    Execution.run lifetime.Token lifetime.Stopped command
                    |> _.GetAwaiter().GetResult()

                let mutates =
                    match command with
                    | Initialize _
                    | RecoverOwner _
                    | EndAccess _
                    | RotateMasterKey _
                    | RotateEncryptionGeneration _
                    | Rebuild _
                    | RepairAttachment _
                    | AdmitRestoredInstallation _
                    | Maintenance _ -> true
                    | _ -> false

                bytes,
                code,
                (code = ExitCode.value ExitCode.OutcomeUnknown
                 || (mutates && code = ExitCode.value ExitCode.Success))
        with _ ->
            let bytes, code = Replies.operatorFault OperatorFault.InternalFailure
            bytes, code, false

    try
        use output = StandardSinks.output ()
        Replies.write output (bytes, code, deliveryUnknown)
    with _ ->
        ExitCode.value (
            if deliveryUnknown then
                ExitCode.OutcomeUnknown
            else
                ExitCode.Failed
        )
