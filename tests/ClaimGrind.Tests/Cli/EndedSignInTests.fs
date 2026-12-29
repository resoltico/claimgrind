module ClaimGrind.Tests.EndedSignInTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.TestSupport

let private required result =
    result |> Result.defaultWith (fun error -> failtestf "%A" error)

let private sync (pending: Task<'value>) = pending.GetAwaiter().GetResult()

let private configuration =
    RemoteConfiguration.fromSettings (function
        | CliSetting.ServiceUrl -> Some "https://service.example/"
        | CliSetting.Issuer -> Some "https://issuer.example/"
        | CliSetting.ClientId -> Some "synthetic-client"
        | CliSetting.AuthMode -> Some "interactive"
        | _ -> None)
    |> required

let private token () =
    let clock = TimeProvider.System

    AccessTokens.fromPartsAt
        {
            Clock = clock
            Utc = clock.GetUtcNow()
            Timestamp = clock.GetTimestamp()
        }
        "Bearer"
        "synthetic-token"
        3600
    |> required

let private active =
    match ResponseExamples.forRepresentation Representation.Data Api.context with
    | RepresentationReply.Data(Outcome.Succeeded data) -> data
    | _ -> failtest "Data fixture required"

let private installation =
    match active.Requester with
    | RequesterState.Active actor -> actor.InstallationId
    | _ -> failtest "Active fixture required"

let private ended =
    {
        Requester = RequesterState.SignInRequired
        TerminationScope = None
        SignInRetryAt = None
    }

let private refusal =
    Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.SignInRequired)

let private page =
    match ResponseExamples.forRepresentation Representation.Data Api.caseAttachments with
    | RepresentationReply.Data(Outcome.Succeeded page) ->
        let recordedBy =
            match active.Requester with
            | RequesterState.Active actor -> actor.Self
            | _ -> failtest "Active fixture required"

        { page with
            Items =
                [
                    {
                        AttachmentId =
                            AttachmentId.create (Guid.Parse "20000000-0000-4000-8000-000000000001")
                            |> Option.get
                        Delivery =
                            AttachmentIntent.create
                                (AttachmentName.parse "note.txt" |> Option.get)
                                3L
                                (AttachmentDigest.hash (ReadOnlySpan<byte> "abc"B))
                            |> Option.get
                        RecordedAt = page.Basis.ObservedAt
                        RecordedBy = recordedBy
                        CanWithdraw = false
                        CanPreview = false
                    }
                ]
        }
    | _ -> failtest "Attachment page fixture required"

let private listing =
    Frames.create Api.caseAttachments { Target = CaseSelector.Id page.CaseId }
    |> required

let private exportSelection =
    Frames.value Api.reminders (CliTransportFixture.frame "reminder.list")
    |> Option.map ExportSelection.Reminders
    |> Option.defaultWith (fun () -> failtest "Reminder selection fixture required")

let private csvPage () =
    let response = new HttpResponseMessage(HttpStatusCode.OK)
    let content = new ByteArrayContent("row\r\n"B)

    content.Headers.TryAddWithoutValidation("Content-Type", ExportTransport.mediaType)
    |> ignore

    content.Headers.TryAddWithoutValidation(
        "Content-Disposition",
        ExportTransport.disposition (ExportTransport.filename exportSelection)
    )
    |> ignore

    content.Headers.ContentEncoding.Add "identity"
    response.Content <- content
    response.Headers.CacheControl <- CacheControlHeaderValue(NoStore = true, NoTransform = true)
    response.Headers.Add(ExportTransport.installationHeader, installation.ToString("D"))
    response.Headers.Add(ExportTransport.completeHeader, ExportTransport.continuingValue)
    response.Headers.Add(ExportTransport.nextHeader, "synthetic-cursor")
    response

/// Runs one command whose protected request number `accepted + 1` is refused, and returns how
/// often the sign-in was retired. The sign-in was valid when the command started.
let private retirements stillValid accepted answer run =
    let mutable protectedCalls = 0
    let mutable refused = false
    let mutable retired = 0

    use handler =
        new CliTransportFixture.Handler(fun request ->
            let path = (request.RequestUri |> nonNull).AbsolutePath

            if path = "/api/context" then
                (if refused && not stillValid then ended else active)
                |> Outcome.Succeeded
                |> RepresentationReply.Data
                |> Codec.encode Api.context.Output
                |> CliTransportFixture.response 200
                |> Task.FromResult
            else
                protectedCalls <- protectedCalls + 1
                refused <- protectedCalls > accepted
                Task.FromResult(answer refused path))

    use client = new HttpClient(handler)

    use processor =
        RemoteFrameProcessor.ForAuthenticatedTest(
            {
                Input = Stream.Null
                Output = Stream.Null
                Errors = Stream.Null
            },
            {
                Configuration = configuration
                Client = client
                TransferClient = client
                IsCurrent = (fun _ -> retired = 0)
                Discard =
                    fun _ ->
                        retired <- retired + 1
                        Task.FromResult()
                Clock = TimeProvider.System
                Approve = None
                JournalDirectory = (fun () -> failtest "A read keeps no recovery record")
            },
            token ()
        )

    run processor
    Expect.isTrue refused "The intended request was refused"
    Expect.equal protectedCalls (accepted + 1) "Nothing is sent after the refusal"
    retired

let private refusedListing () =
    RepresentationReply.Data(Outcome.Rejected refusal)
    |> Codec.encode Api.caseAttachments.Output
    |> CliTransportFixture.response 200

let private refusedStatus write failure =
    let status =
        [ 200; 401; 403; 409; 422 ]
        |> List.find (fun status ->
            Codec.encode write failure
            |> StrictJson.read Limits.MaximumResponseBytes
            |> Result.exists (ApplicationReplyHttp.matchesStatus status))

    CliTransportFixture.response status (Codec.encode write failure)

let private paths =
    [
        "a command",
        0,
        (fun _ _ -> refusedListing ()),
        (fun (processor: RemoteFrameProcessor) ->
            let reply = processor.Exchange(listing, CancellationToken.None) |> sync
            Expect.equal reply.ExitCode 2 "The command is refused")

        "a later export page",
        1,
        (fun refused _ ->
            if refused then
                HumanReplies.transferRejection refusal
                |> ExportFailure.Rejected
                |> refusedStatus ExportTransport.failure
            else
                csvPage ()),
        (fun processor ->
            let mutable pages = 0

            let result =
                processor.Export(
                    CliTransportFixture.frame "reminder.list",
                    exportSelection,
                    Some { Limit = 1; After = None },
                    (fun _ -> pages <- pages + 1),
                    CancellationToken.None
                )
                |> sync

            Expect.equal pages 1 "The first page was published"

            match result with
            | Error(ExportDownloadFailure.Export(ExportFailure.Rejected _)) -> ()
            | other -> failtestf "The page's own refusal is reported: %A" other)

        "a download's listing",
        0,
        (fun _ _ -> refusedListing ()),
        (fun processor ->
            match
                processor.Download(
                    {
                        Target = CaseSelector.Id page.CaseId
                        AttachmentId = page.Items.Head.AttachmentId
                    },
                    CancellationToken.None
                )
                |> sync
            with
            | Error(AttachmentDownloadFailure.Access _) -> ()
            | other -> failtestf "The listing's refusal is reported: %A" other)

        "a download's transfer",
        1,
        (fun refused _ ->
            if refused then
                let response =
                    HumanReplies.transferRejection refusal
                    |> AttachmentTransferFailure.Rejected
                    |> refusedStatus AttachmentTransport.failure

                response.Headers.Add("ClaimGrind-Installation", installation.ToString("D"))
                response
            else
                RepresentationReply.Data(Outcome.Succeeded page)
                |> Codec.encode Api.caseAttachments.Output
                |> CliTransportFixture.response 200),
        (fun processor ->
            match
                processor.Download(
                    {
                        Target = CaseSelector.Id page.CaseId
                        AttachmentId = page.Items.Head.AttachmentId
                    },
                    CancellationToken.None
                )
                |> sync
            with
            | Error(AttachmentDownloadFailure.Refused(AttachmentTransferFailure.Rejected _)) -> ()
            | other -> failtestf "The transfer's refusal is reported: %A" other)
    ]

[<Tests>]
let tests =
    testList
        "a sign-in that ends during a command"
        [
            for name, accepted, answer, run in paths do
                testCase $"{name} refused for it retires the sign-in once" (fun () ->
                    Expect.equal
                        (retirements false accepted answer run)
                        1
                        "The next command starts a new sign-in")

                testCase $"{name} refused for another reason keeps the sign-in" (fun () ->
                    Expect.equal
                        (retirements true accepted answer run)
                        0
                        "The person is not asked to sign in again")
        ]
