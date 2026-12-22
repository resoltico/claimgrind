/// The synthetic work recorded for each case, as the operation inputs a client sends. Each case's
/// mix of tasks depends only on the generator seed and the case's index, so every executor records
/// the same tasks; operation identities are minted when a step is sent, as clients do.
module ClaimGrind.LedgerSeeder.Plan

open System
open System.Text.Json.Nodes

/// One operation's input for a case whose identity is the opening operation's.
[<NoEquality; NoComparison>]
type Step =
    | Submit of task: string * input: (Guid -> JsonObject)
    /// Erasure needs the review token the case currently offers, so it is read when sent.
    | Erase of expectedRevision: int64

let private target (caseId: Guid) =
    JsonObject(
        dict
            [
                "kind", JsonValue.Create "ID" :> JsonNode
                "caseId", JsonValue.Create(caseId.ToString "D")
            ]
    )

let private binding kind (members: (string * JsonNode) list) =
    JsonObject(dict (("kind", JsonValue.Create(kind: string) :> JsonNode) :: members))

let private inputs (members: (string * string) list) =
    JsonObject(
        dict (
            members
            |> List.map (fun (name, value) -> name, JsonValue.Create value :> JsonNode)
        )
    )

let private frame task (binding: JsonObject) (inputs: JsonNode) =
    JsonObject(
        dict
            [
                "task", JsonValue.Create(task: string) :> JsonNode
                "binding", binding :> JsonNode
                "inputs", inputs
            ]
    )

let private words =
    [|
        "claimant"
        "called"
        "about"
        "invoice"
        "repair"
        "estimate"
        "documents"
        "received"
        "pending"
        "insurer"
        "confirmed"
        "translation"
        "review"
    |]

let private noteText (rng: Random) =
    String.Join(" ", Array.init (20 + rng.Next 60) (fun _ -> words[rng.Next words.Length]))

/// The opening frame; its operation identity becomes the case's.
let opening index =
    let parties =
        JsonArray(
            [|
                JsonObject(
                    dict
                        [
                            "input:partyRole", JsonValue.Create "CLAIMANT" :> JsonNode
                            "input:partyName",
                            JsonValue.Create(sprintf "Synthetic claimant %07d" index)
                        ]
                )
                :> JsonNode
                JsonObject(
                    dict
                        [
                            "input:partyRole", JsonValue.Create "INSURER" :> JsonNode
                            "input:partyName", JsonValue.Create "Example Responsible Insurer"
                        ]
                )
            |]
        )

    let values =
        inputs
            [
                "field:policyNumber", sprintf "SYN-%07d" index
                "field:incidentDate", "2026-08-01"
                if index % 10 <> 0 then
                    "field:receivedDate", sprintf "2026-07-%02d" (1 + index % 28)
                "field:incidentCountry", "LT"
                "field:claimedAmount", "1000.00"
                "field:claimedCurrency", "EUR"
            ]

    values["input:parties"] <- parties
    frame "case.open" (binding "CASE" [ "expectedRevision", JsonValue.Create 0L ]) values

/// The steps after the opening, in order.
let after seed index =
    // HashCode.Combine is randomized per process; this mix is the same in every run.
    let rng = Random(int ((int64 seed * 1000003L + int64 index) % 2147483647L))
    let revision = ref 1L

    [
        for _ in 1 .. rng.Next 4 do
            let text = noteText rng

            Submit(
                "note.add",
                fun caseId ->
                    frame
                        "note.add"
                        (binding "NOTE" [ "target", target caseId ])
                        (inputs [ "input:noteText", text ])
            )

        if rng.Next 2 = 0 then
            Submit(
                "work.update",
                fun caseId ->
                    frame
                        "work.update"
                        (binding
                            "WORK"
                            [ "target", target caseId; "expectedRevision", JsonValue.Create 0L ])
                        (inputs [ "field:handlingSummary", "Awaiting repair estimate" ])
            )

        if rng.Next 5 < 2 then
            let due = sprintf "2027-%02d-%02d" (1 + rng.Next 12) (1 + rng.Next 28)

            Submit(
                "reminder.create",
                fun caseId ->
                    frame
                        "reminder.create"
                        (binding "REMINDER" [ "target", target caseId ])
                        (inputs
                            [
                                "input:kind", "FOLLOW_UP"
                                "input:reminderAction", "Chase documents"
                                "input:reminderDueDate", due
                            ])
            )

        if rng.Next 5 < 3 then
            let decided = revision.Value

            Submit(
                "case.decide",
                fun caseId ->
                    frame
                        "case.decide"
                        (binding
                            "CASE"
                            [
                                "target", target caseId
                                "expectedRevision", JsonValue.Create decided
                            ])
                        (inputs
                            [
                                "field:paymentDecisionDate", "2026-08-15"
                                "field:payableAmount", "750.00"
                                "field:payableCurrency", "EUR"
                            ])
            )

            revision.Value <- revision.Value + 1L

            if rng.Next 3 < 2 then
                Submit(
                    "case.recordPayment",
                    fun caseId ->
                        frame
                            "case.recordPayment"
                            (binding "PAYMENT" [ "target", target caseId ])
                            (inputs
                                [
                                    "field:paymentDate", "2026-08-20"
                                    "field:paidAmount", "750.00"
                                    "field:paidCurrency", "EUR"
                                    "input:direction", "PAID"
                                ])
                )

                revision.Value <- revision.Value + 1L

        if index % 100 = 37 then
            Erase revision.Value
    ]

/// The erasure frame, with the token the case offered.
let erasure (caseId: Guid) (expectedRevision: int64) (token: string) =
    frame
        "case.erase"
        (binding
            "CASE"
            [
                "target", target caseId
                "expectedRevision", JsonValue.Create expectedRevision
                "erasureReviewToken", JsonValue.Create token
            ])
        (JsonObject())
