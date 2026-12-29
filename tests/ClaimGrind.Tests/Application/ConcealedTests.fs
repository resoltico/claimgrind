module ClaimGrind.Tests.ConcealedTests

open System
open System.IO
open System.Text.Json
open Expecto
open Microsoft.Extensions.Logging
open ClaimGrind.Application.ReadModel

/// A record shaped like a read-model row that captures private values beside public ones.
type private Row =
    {
        Reference: string
        Amount: Concealed<decimal>
        FollowUp: Concealed<DateOnly>
        Responsible: Concealed<Guid>
        Dues: Concealed<DateOnly> array
    }

let private amount = 9876543.21m
let private followUp = DateOnly(2091, 7, 13)
let private responsible = Guid.Parse "5eaf0d1e-7a11-4c0d-9e1d-c0ffee5ec2e7"

let private planted =
    [ "9876543"; "2091"; "07/13"; "7/13"; "5eaf0d1e"; "c0ffee5ec2e7" ]

let private row =
    {
        Reference = "PUBLIC-REF"
        Amount = Concealed amount
        FollowUp = Concealed followUp
        Responsible = Concealed responsible
        Dues = [| Concealed followUp |]
    }

let private absent (rendering: string) (form: string) =
    for value in planted do
        Expect.isFalse (rendering.Contains value) $"{form} does not show the private value {value}"

    Expect.isTrue
        (rendering.Contains "<concealed>" || form.StartsWith "exception")
        $"{form} shows the placeholder"

/// Read-model rows with private values planted in every concealed column.
let private caseRow: CaseRow =
    {
        CaseId = Guid.Parse "0b0b0b0b-0000-4000-8000-000000000001"
        Reference = "PUBLIC-REF"
        Revision = 3L
        Lifecycle = "ACTIVE"
        Status = ValueSome "OPENED"
        Outcome = ValueSome "SETTLED"
        ChangedAt = DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)
        Registered = DateOnly(2026, 1, 2)
        Closed = ValueSome(DateOnly(2026, 1, 3))
        LastActivity = DateOnly(2026, 1, 4)
        Responsible = Concealed(ValueSome responsible)
        FollowUp = Concealed(ValueSome followUp)
        DeadlineDue = Concealed(ValueSome followUp)
        Progress = Concealed(ValueSome "PARTLY_PAID")
        ReceivedOn = Concealed(ValueSome followUp)
        Claimed = Concealed(ValueSome { Amount = amount; Currency = "EUR" })
        Payable = Concealed(ValueSome { Amount = amount; Currency = "EUR" })
        PaymentReview = Concealed(ValueSome true)
        Totals = Concealed Map.empty
    }

let private reminderRow: ReminderRow =
    {
        ReminderId = Guid.Parse "0b0b0b0b-0000-4000-8000-000000000002"
        CaseId = caseRow.CaseId
        Revision = 1L
        State = ValueSome "PENDING"
        Due = Concealed(ValueSome followUp)
        Kind = Concealed(ValueSome "PARTLY_PAID")
        DoneOn = Concealed(ValueSome followUp)
    }

/// Tokens of the planted private values that are not also public values of the rows.
let private plantedInRows = planted @ [ "PARTLY_PAID" ]

let private hidden (rendering: string) (form: string) =
    for value in plantedInRows do
        Expect.isFalse (rendering.Contains value) $"{form} does not show the private value {value}"

/// The product writes its own JSON with the serializer's defaults; the web defaults and public
/// fields are the other settings a serializer might be given.
let private serializerSettings =
    [
        "default settings", JsonSerializerOptions()
        "web settings", JsonSerializerOptions(JsonSerializerDefaults.Web)
        "public fields included", JsonSerializerOptions(IncludeFields = true)
    ]

/// Records what any logging provider receives: the formatted message, each structured value as
/// a provider renders it, and the exception.
type private Capture() =
    let written = Collections.Generic.List<string>()
    member _.Text = String.concat "\n" written

    interface ILogger with
        member _.BeginScope _ = null
        member _.IsEnabled _ = true

        member _.Log(_, _, state, error, formatter) =
            written.Add(formatter.Invoke(state, error))

            match box state with
            | :? Collections.Generic.IEnumerable<Collections.Generic.KeyValuePair<string, obj>> as values ->
                for pair in values do
                    written.Add(pair.Key + "=" + string pair.Value)
            | _ -> ()

            match error with
            | null -> ()
            | error -> written.Add(error.ToString())

[<Tests>]
let tests =
    testList
        "concealed values"
        [
            testCase "formatting never shows a concealed value"
            <| fun () ->
                absent (sprintf "%A" row) "%A of a row"
                absent (sprintf "%A" row.Amount) "%A of a value"
                absent (sprintf "%O" row) "%O of a row"
                absent (string row) "string of a row"
                absent (row.ToString()) "ToString of a row"
                absent (string row.FollowUp) "string of a value"
                absent $"{row.Responsible}" "interpolation of a value"
                absent $"{row}" "interpolation of a row"
                absent (sprintf "%A" row.Dues) "%A of an array"

                let failure =
                    try
                        failwithf "Could not apply %A" row
                    with error ->
                        error

                absent failure.Message "exception message"
                absent (failure.ToString()) "exception text"

                let wrapped = InvalidOperationException($"Row {row} failed", failure)
                absent (wrapped.ToString()) "exception text with an inner exception"

            testCase "formatting never shows a read-model row's private values"
            <| fun () ->
                hidden (sprintf "%A" caseRow) "%A of a case row"
                hidden (string caseRow) "string of a case row"
                hidden $"{caseRow}" "interpolation of a case row"
                hidden (sprintf "%A" reminderRow) "%A of a reminder row"
                hidden $"{reminderRow}" "interpolation of a reminder row"
                Expect.stringContains (sprintf "%A" caseRow) "PUBLIC-REF" "Public values still show"

            testCase "JSON serialization never writes a concealed value"
            <| fun () ->
                for name, settings in serializerSettings do
                    Expect.equal
                        (JsonSerializer.Serialize(Concealed amount, settings))
                        "{}"
                        $"A concealed value is an empty object with {name}"

                    hidden (JsonSerializer.Serialize(caseRow, settings)) $"A case row with {name}"

                    hidden
                        (JsonSerializer.Serialize(reminderRow, settings))
                        $"A reminder row with {name}"

                    hidden (JsonSerializer.Serialize(row, settings)) $"A record with {name}"

            testCase "logging never writes a concealed value"
            <| fun () ->
                let capture = Capture()
                let logger = capture :> ILogger
                let failure = InvalidOperationException($"Applying {caseRow} failed")
                logger.LogError(failure, "Row {Row} as {@Row}", caseRow, caseRow)

                logger.LogInformation(
                    "Reminder {Reminder} and value {Value}",
                    reminderRow,
                    Concealed amount
                )

                Expect.stringContains capture.Text "PUBLIC-REF" "The capture holds the rows"
                hidden capture.Text "Structured logging"

                use sink = new StringWriter()

                use provider =
                    new ClaimGrind.Server.FrameworkExceptionLog(
                        ClaimGrind.Server.RequestLog.reportException sink
                    )

                (provider :> ILoggerProvider)
                    .CreateLogger("framework")
                    .LogError(failure, "Row {Row} as {@Row}", caseRow, caseRow)

                Expect.stringContains
                    (string sink)
                    "InvalidOperationException"
                    "The product's log wrote the failure"

                hidden (string sink) "The product's exception log"

            testCase "the value stays available to the code that reads it"
            <| fun () ->
                Expect.equal (row.Amount.Reveal()) amount "The amount"
                Expect.equal (row.FollowUp.Reveal()) followUp "The date"
                Expect.equal (row.Responsible.Reveal()) responsible "The actor"
        ]
