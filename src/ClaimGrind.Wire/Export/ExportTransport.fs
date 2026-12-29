namespace ClaimGrind.Wire

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Json
open System.Net.Http

[<RequireQualifiedAccess>]
type ExportFailure =
    | Rejected of TransferRejection
    | Failed of CoreFault
    | LimitExceeded of HumanAdvice
    | ProcessingTimeout of HumanAdvice
    | InvalidContinuation of HumanAdvice

/// Page mode uses the same selection and CSV representation as a bounded export.
type ExportPageWindow = { Limit: int; After: string option }

/// A successful complete document is encoded directly as CSV; only failures have JSON grammar.
module ExportTransport =
    let method = HttpMethod.Post

    open Codec
    let token = "export"
    let path = "/api/" + token
    let mediaType = "text/csv; charset=utf-8"
    let successMediaType = "text/csv"

    [<Literal>]
    let MaximumObjectBytes = 4194304

    let installationHeader = "ClaimGrind-Installation"
    /// Names the person whom the reply was authorized for. A client drops it for anyone else.
    let requesterHeader = "ClaimGrind-Requester"
    let pageSizeHeader = "ClaimGrind-Export-Page-Size"
    let afterHeader = "ClaimGrind-Export-After"
    let completeHeader = "ClaimGrind-Export-Complete"
    let completeValue = "true"
    let continuingValue = "false"
    let nextHeader = "ClaimGrind-Export-Next"
    let maximumContinuationCharacters = Paging.MaximumCaseCursorCharacters + 65

    let disposition filename =
        "attachment; filename=\"" + filename + "\""

    let request =
        taggedOn
            "query"
            "ExportRequest"
            [
                variant
                    "case.list"
                    ExportSelection.Cases
                    (function
                    | ExportSelection.Cases value -> Some value
                    | _ -> None)
                    (record id |> field "selection" id RequestCodecs.caseFilter)
                variant
                    "case.summary"
                    ExportSelection.CaseSummary
                    (function
                    | ExportSelection.CaseSummary value -> Some value
                    | _ -> None)
                    (record id |> field "selection" id RequestCodecs.caseSummarySelection)
                variant
                    "case.timeline"
                    ExportSelection.Timeline
                    (function
                    | ExportSelection.Timeline value -> Some value
                    | _ -> None)
                    (record id |> field "selection" id RequestCodecs.timelineSelection)
                variant
                    "reminder.list"
                    ExportSelection.Reminders
                    (function
                    | ExportSelection.Reminders value -> Some value
                    | _ -> None)
                    (record id |> field "selection" id RequestCodecs.reminderSelection)
                variant
                    "people.history"
                    ExportSelection.PeopleHistory
                    (function
                    | ExportSelection.PeopleHistory value -> Some value
                    | _ -> None)
                    (record id |> field "selection" id RequestCodecs.peopleHistorySelection)
            ]

    let private outcome =
        taggedOn
            "kind"
            "ExportFailure"
            [
                variant
                    "REJECTED"
                    ExportFailure.Rejected
                    (function
                    | ExportFailure.Rejected value -> Some value
                    | _ -> None)
                    (record id |> field "rejection" id HumanReplies.transferRejectionCodec)
                variant
                    "FAILED"
                    ExportFailure.Failed
                    (function
                    | ExportFailure.Failed value -> Some value
                    | _ -> None)
                    (record id |> field "fault" id DiagnosticCodecs.fault)
                variant
                    "LIMIT_EXCEEDED"
                    ExportFailure.LimitExceeded
                    (function
                    | ExportFailure.LimitExceeded value -> Some value
                    | _ -> None)
                    (record id |> field "advice" id PresentedMessageCodecs.advice)
                variant
                    "PROCESSING_TIMEOUT"
                    ExportFailure.ProcessingTimeout
                    (function
                    | ExportFailure.ProcessingTimeout value -> Some value
                    | _ -> None)
                    (record id |> field "advice" id PresentedMessageCodecs.advice)
                variant
                    "INVALID_CONTINUATION"
                    ExportFailure.InvalidContinuation
                    (function
                    | ExportFailure.InvalidContinuation value -> Some value
                    | _ -> None)
                    (record id |> field "advice" id PresentedMessageCodecs.advice)
            ]

    let failure =
        record id |> field "outcome" id outcome |> build |> named "ExportFailureReply"

    let failureReply value =
        {
            ClassifiedReply.Wire = failure.Write value
            Class =
                match value with
                | ExportFailure.Rejected _ -> ReplyKind.Rejected
                | ExportFailure.Failed _
                | ExportFailure.LimitExceeded _
                | ExportFailure.ProcessingTimeout _
                | ExportFailure.InvalidContinuation _ -> ReplyKind.Failed
            Fault =
                match value with
                | ExportFailure.Failed fault -> Some fault
                | ExportFailure.Rejected _
                | ExportFailure.LimitExceeded _
                | ExportFailure.ProcessingTimeout _
                | ExportFailure.InvalidContinuation _ -> None
        }

    let filenamesByQuery =
        Map.ofList
            [
                QueryTaskId.key QueryTaskId.CaseList, "claimgrind-cases.csv"
                QueryTaskId.key QueryTaskId.CaseSummary, "claimgrind-case-summary.csv"
                QueryTaskId.key QueryTaskId.CaseTimeline, "claimgrind-case-timeline.csv"
                QueryTaskId.key QueryTaskId.ReminderList, "claimgrind-reminders.csv"
                QueryTaskId.key QueryTaskId.PeopleHistory, "claimgrind-people-history.csv"
            ]

    let filenames = filenamesByQuery |> Map.values |> Seq.toList

    let filename selection =
        filenamesByQuery[ExportSelection.query selection |> QueryTaskId.key]
