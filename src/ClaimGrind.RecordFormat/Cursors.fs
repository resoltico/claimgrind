namespace ClaimGrind.RecordFormat

open ClaimGrind.Json

open System
open System.Globalization
open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type CaseListPosition =
    | Reference of string
    | Recent of changedAt: DateTimeOffset * reference: string
    | Received of receivedOn: CalendarDate option * reference: string
    | FollowUp of followUp: CalendarDate option * reference: string

module CaseListPosition =
    let reference =
        function
        | CaseListPosition.Reference reference
        | CaseListPosition.Recent(_, reference)
        | CaseListPosition.Received(_, reference)
        | CaseListPosition.FollowUp(_, reference) -> reference

    let create order changedAt receivedOn followUp reference =
        match order with
        | CaseListOrder.Reference -> CaseListPosition.Reference(CaseReference.key reference)
        | CaseListOrder.Recent -> CaseListPosition.Recent(changedAt, CaseReference.key reference)
        | CaseListOrder.Received ->
            CaseListPosition.Received(receivedOn, CaseReference.key reference)
        | CaseListOrder.NextReminder ->
            CaseListPosition.FollowUp(followUp, CaseReference.key reference)

type CaseReportPosition =
    {
        GroupOrder: string
        CurrencyOrder: string
    }

module CaseReportPosition =
    let missing = "~"

    let rank value values =
        values |> List.findIndex ((=) value) |> (+) 1 |> string

    let ranked order values =
        values |> List.tryFind (fun value -> rank value values = order)

    let admits grouping position =
        let grouped =
            match grouping with
            | None -> position.GroupOrder = ""
            | Some grouping when position.GroupOrder = missing ->
                MissingCaseGroup.forGrouping grouping |> Option.isSome
            | Some CaseGrouping.RegisteredMonth
            | Some CaseGrouping.ReceivedMonth
            | Some CaseGrouping.ClosedMonth -> CaseMonth.parse position.GroupOrder |> Result.isOk
            | Some CaseGrouping.Responsible ->
                match Guid.TryParseExact(position.GroupOrder, "D") with
                | true, id ->
                    ActorId.create id
                    |> Option.exists (fun actor -> ActorId.format actor = position.GroupOrder)
                | _ -> false
            | Some CaseGrouping.Outcome ->
                ranked position.GroupOrder (Vocabulary.all ClosureOutcome.vocabulary)
                |> Option.isSome
            | Some CaseGrouping.DaysOpen ->
                ranked position.GroupOrder (Vocabulary.all DaysOpenBand.vocabulary)
                |> Option.isSome

        grouped
        && (position.CurrencyOrder = ""
            || Currency.parse position.CurrencyOrder |> Result.isOk)

type GrantPosition = { Role: Role; CaseId: CaseId option }

type TimelinePosition =
    {
        BeforePosition: EffectPosition
        Range: ChangeRange option
    }

/// Plain positions convey no access. Every selection authorizes before decoding.
type AccessRequestPosition =
    {
        LastSeen: DateTimeOffset
        PrincipalKey: string
    }

module Cursors =
    [<Literal>]
    let MaximumTokenCharacters = 512

    let private base64 (bytes: byte array) =
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let private encode (installation: Guid) members =
        JsonValue.Object(
            ("installationId", JsonValue.String(installation.ToString("D"))) :: members
        )
        |> CanonicalWriter.bytes
        |> base64

    let private alphabet character =
        (character >= 'A' && character <= 'Z')
        || (character >= 'a' && character <= 'z')
        || (character >= '0' && character <= '9')
        || character = '-'
        || character = '_'

    let private decode (installation: Guid) maximum read (token: string) =
        if
            String.IsNullOrEmpty token
            || token.Length > maximum
            || token.Length % 4 = 1
            || not (Seq.forall alphabet token)
        then
            Error Refusal.InvalidCursor
        else
            try
                let padded =
                    token.Replace('-', '+').Replace('_', '/')
                    + String('=', (4 - token.Length % 4) % 4)

                let bytes = Convert.FromBase64String padded

                match StrictJson.read maximum bytes with
                | Error _ -> Error Refusal.InvalidCursor
                | Ok value ->
                    if base64 bytes <> token || CanonicalWriter.bytes value <> bytes then
                        Error Refusal.InvalidCursor
                    else
                        let scoped =
                            match value with
                            | JsonValue.Object members when
                                JsonValue.tryMember "installationId" value =
                                    Some(JsonValue.String(installation.ToString("D")))
                                ->
                                read (
                                    JsonValue.Object(
                                        members |> List.filter (fst >> (<>) "installationId")
                                    )
                                )
                            | _ -> None

                        match scoped with
                        | Some position -> Ok position
                        | None -> Error Refusal.InvalidCursor
            with
            | :? ArgumentException
            | :? FormatException
            | :? InvalidOperationException -> Error Refusal.InvalidCursor

    let private reference value =
        (CaseReference.parse
         >> Result.map ignore
         >> Result.mapError (fun violation ->
             Refusal.invalidInput (InputTarget.Field BusinessField.CaseReference, violation)))
            value
        |> Result.isOk
        && CaseReference.key value = value

    let private uuid create value =
        match Guid.TryParseExact((value: string), "D") with
        | true, id when id.ToString("D") = value -> create id
        | _ -> None

    let private caseFilters (filter: CaseListFilter<CaseSearchText>) =
        JsonValue.Object
            [
                "lifecycle",
                JsonValue.Array(filter.Lifecycles |> List.map (Lifecycle.token >> JsonValue.String))
                "status",
                JsonValue.Array(filter.Statuses |> List.map (CaseStatus.token >> JsonValue.String))
                "progress",
                JsonValue.Array(
                    filter.Progress |> List.map (CaseProgress.token >> JsonValue.String)
                )
                "text",
                filter.Text
                |> Option.map (CaseSearchText.value >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
                "order",
                JsonValue.String(CaseListOrder.token (CaseListFilter.effectiveOrder filter))
                "nextReminderTiming",
                filter.NextReminderTiming
                |> Option.map (NextReminderTiming.token >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
                "assignment",
                filter.Assignment
                |> Option.map (CaseAssignment.token >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
                "responsibleActor",
                filter.ResponsibleActor
                |> Option.map (ActorId.format >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
                "view",
                filter.View
                |> Option.map (CaseView.token >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
                for KeyValue(kind, date) in filter.Dates do
                    CaseDateFilter.token kind, JsonValue.String(CalendarDate.format date)
            ]

    let private reportScope requester date filter grouping =
        JsonValue.Object
            [
                "requester", JsonValue.String(ActorId.format requester)
                "businessDate", JsonValue.String(CalendarDate.format date)
                "filter", caseFilters filter
                "groupBy",
                grouping
                |> Option.map (Vocabulary.token CaseGrouping.vocabulary >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
            ]
        |> CanonicalWriter.bytes
        |> System.Security.Cryptography.SHA256.HashData
        |> base64

    let caseReportScope (installation: Guid) requester date filter grouping =
        installation.ToString("D") + ":" + reportScope requester date filter grouping

    let encodeCaseReport installation requester date filter grouping position =
        if not (CaseReportPosition.admits grouping position) then
            invalidArg (nameof position) "Invalid report position."

        encode
            installation
            [
                "kind", JsonValue.String "CASE_REPORT"
                "scope", JsonValue.String(reportScope requester date filter grouping)
                "group", JsonValue.String position.GroupOrder
                "currency", JsonValue.String position.CurrencyOrder
            ]

    let decodeCaseReport installation requester date filter grouping =
        let scope = reportScope requester date filter grouping

        decode installation MaximumTokenCharacters (function
            | JsonValue.Object [ "currency", JsonValue.String currency
                                 "group", JsonValue.String group
                                 "kind", JsonValue.String "CASE_REPORT"
                                 "scope", JsonValue.String actual ] when actual = scope ->
                let position =
                    {
                        GroupOrder = group
                        CurrencyOrder = currency
                    }

                if CaseReportPosition.admits grouping position then
                    Some position
                else
                    None
            | _ -> None)

    let private instant (value: string) =
        match
            DateTimeOffset.TryParseExact(
                value,
                "O",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None
            )
        with
        | true, parsed when
            parsed.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) = value
            && RecordedInstant.hasMicrosecondPrecision parsed
            ->
            Some parsed
        | _ -> None

    let encodeCases installation (filter: CaseListFilter<CaseSearchText>) position =
        let after =
            match (CaseListFilter.effectiveOrder filter), position with
            | CaseListOrder.Reference, CaseListPosition.Reference reference ->
                JsonValue.Object [ "reference", JsonValue.String(CaseReference.key reference) ]
            | CaseListOrder.Recent, CaseListPosition.Recent(changedAt, reference) ->
                if not (RecordedInstant.hasMicrosecondPrecision changedAt) then
                    invalidArg (nameof position) "Use microsecond precision."

                JsonValue.Object
                    [
                        "reference", JsonValue.String(CaseReference.key reference)
                        "changedAt",
                        JsonValue.String(
                            changedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                        )
                    ]
            | CaseListOrder.Received, CaseListPosition.Received(date, reference) ->
                JsonValue.Object
                    [
                        "receivedOn",
                        date
                        |> Option.map (CalendarDate.format >> JsonValue.String)
                        |> Option.defaultValue JsonValue.Null
                        "reference", JsonValue.String(CaseReference.key reference)
                    ]
            | CaseListOrder.NextReminder, CaseListPosition.FollowUp(date, reference) ->
                JsonValue.Object
                    [
                        "followUpDate",
                        date
                        |> Option.map (CalendarDate.format >> JsonValue.String)
                        |> Option.defaultValue JsonValue.Null
                        "reference", JsonValue.String(CaseReference.key reference)
                    ]
            | _ -> invalidArg (nameof position) "The position must match the selected order."

        encode
            installation
            [
                "after", after
                "filters", caseFilters filter
                "kind", JsonValue.String "CASES"
                "v", JsonValue.Integer 1L
            ]

    let private casePosition order =
        function
        | JsonValue.Object [ "reference", JsonValue.String after ] when
            order = CaseListOrder.Reference && reference after
            ->
            Some(CaseListPosition.Reference after)
        | JsonValue.Object [ "changedAt", JsonValue.String changedAt
                             "reference", JsonValue.String after ] when
            order = CaseListOrder.Recent && reference after
            ->
            instant changedAt
            |> Option.map (fun time -> CaseListPosition.Recent(time, after))
        | JsonValue.Object [ "receivedOn", date; "reference", JsonValue.String after ] when
            order = CaseListOrder.Received && reference after
            ->
            match date with
            | JsonValue.Null -> Some(CaseListPosition.Received(None, after))
            | JsonValue.String raw ->
                CalendarDate.parse raw
                |> Result.toOption
                |> Option.map (fun date -> CaseListPosition.Received(Some date, after))
            | _ -> None
        | JsonValue.Object [ "followUpDate", date; "reference", JsonValue.String after ] when
            order = CaseListOrder.NextReminder && reference after
            ->
            match date with
            | JsonValue.Null -> Some(CaseListPosition.FollowUp(None, after))
            | JsonValue.String raw ->
                CalendarDate.parse raw
                |> Result.toOption
                |> Option.map (fun date -> CaseListPosition.FollowUp(Some date, after))
            | _ -> None
        | _ -> None

    let decodeCases installation (filter: CaseListFilter<CaseSearchText>) token =
        decode
            installation
            16384
            (function
            | JsonValue.Object [ "after", after
                                 "filters", filters
                                 "kind", JsonValue.String "CASES"
                                 "v", JsonValue.Integer 1L ] when
                CanonicalWriter.bytes filters = CanonicalWriter.bytes (caseFilters filter)
                ->
                casePosition (CaseListFilter.effectiveOrder filter) after
            | _ -> None)
            token

    let private encodeCaseLookup kind installation caseId after =
        encode
            installation
            [
                "kind", JsonValue.String kind
                "v", JsonValue.Integer 1L
                "caseId", JsonValue.String(CaseId.format caseId)
                "after", JsonValue.String after
            ]

    let private decodeCaseLookup kind create installation caseId token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "after", JsonValue.String after
                                 "caseId", JsonValue.String target
                                 "kind", JsonValue.String actualKind
                                 "v", JsonValue.Integer 1L ] when
                actualKind = kind && uuid CaseId.create target = Some caseId
                ->
                uuid create after
            | _ -> None)
            token

    let encodeAssignees installation caseId after =
        encodeCaseLookup "ASSIGNEES" installation caseId (ActorId.format after)

    let decodeAssignees installation caseId token =
        decodeCaseLookup "ASSIGNEES" ActorId.create installation caseId token

    let encodeParties installation caseId after =
        encodeCaseLookup "PARTIES" installation caseId (PartyId.format after)

    let decodeParties installation caseId token =
        decodeCaseLookup "PARTIES" PartyId.create installation caseId token

    let private accessRequestKey (key: string) =
        key.Length = 64
        && Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) key

    let encodeAccessRequests installation (after: AccessRequestPosition) =
        if
            not (
                RecordedInstant.hasMicrosecondPrecision after.LastSeen
                && accessRequestKey after.PrincipalKey
            )
        then
            invalidArg (nameof after) "Invalid access-request position."

        encode
            installation
            [
                "kind", JsonValue.String "ACCESS_REQUESTS"
                "v", JsonValue.Integer 1L
                "lastSeen",
                JsonValue.String(
                    after.LastSeen.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                )
                "key", JsonValue.String after.PrincipalKey
            ]

    let decodeAccessRequests maximum installation token =
        decode
            installation
            maximum
            (function
            | JsonValue.Object [ "key", JsonValue.String key
                                 "kind", JsonValue.String "ACCESS_REQUESTS"
                                 "lastSeen", JsonValue.String seen
                                 "v", JsonValue.Integer 1L ] when accessRequestKey key ->
                instant seen
                |> Option.map (fun date ->
                    {
                        AccessRequestPosition.LastSeen = date
                        PrincipalKey = key
                    })
            | _ -> None)
            token

    let private actorQueryFingerprint text =
        text
        |> Option.map (fun value ->
            System.Text.Encoding.UTF8.GetBytes(
                "claimgrind/directory-text-query/1\n" + DirectorySearchText.value value
            )
            |> System.Security.Cryptography.SHA256.HashData
            |> Convert.ToHexStringLower
            |> JsonValue.String)
        |> Option.defaultValue JsonValue.Null

    let encodeActors installation text role (after: ActorId) =
        encode
            installation
            [
                "after", JsonValue.String(ActorId.format after)
                "kind", JsonValue.String "ACTORS"
                "query", actorQueryFingerprint text
                "role",
                (role
                 |> Option.map (Role.token >> JsonValue.String)
                 |> Option.defaultValue JsonValue.Null)
                "v", JsonValue.Integer 1L
            ]

    let decodeActors maximum installation text role token =
        let expected = actorQueryFingerprint text

        let expectedRole =
            role
            |> Option.map (Role.token >> JsonValue.String)
            |> Option.defaultValue JsonValue.Null

        decode
            installation
            maximum
            (function
            | JsonValue.Object [ "after", JsonValue.String after
                                 "kind", JsonValue.String "ACTORS"
                                 "query", actual
                                 "role", actualRole
                                 "v", JsonValue.Integer 1L ] when
                actual = expected && actualRole = expectedRole
                ->
                uuid ActorId.create after
            | _ -> None)
            token

    let encodeGrants installation (actorId: ActorId) (after: GrantPosition) =
        let position =
            JsonValue.Object
                [
                    "caseId",
                    after.CaseId
                    |> Option.map (fun id -> JsonValue.String(CaseId.format id))
                    |> Option.defaultValue JsonValue.Null
                    "role", JsonValue.String(Role.token after.Role)
                ]

        encode
            installation
            [
                "actor", JsonValue.String(ActorId.format actorId)
                "after", position
                "kind", JsonValue.String "GRANTS"
                "v", JsonValue.Integer 1L
            ]

    let private grant role caseId =
        let scope =
            match caseId with
            | JsonValue.Null -> Some None
            | JsonValue.String value -> uuid CaseId.create value |> Option.map Some
            | _ -> None

        match (Vocabulary.tryParse Role.vocabulary) role, scope with
        | Some role, Some caseId -> Some { Role = role; CaseId = caseId }
        | _ -> None

    let decodeGrants installation actorId token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "actor", JsonValue.String target
                                 "after",
                                 JsonValue.Object [ "caseId", caseId; "role", JsonValue.String role ]
                                 "kind", JsonValue.String "GRANTS"
                                 "v", JsonValue.Integer 1L ] when
                uuid ActorId.create target = Some actorId
                ->
                grant role caseId
            | _ -> None)
            token

    let private effectPosition position =
        JsonValue.Object
            [
                "effectIndex", JsonValue.Integer(int64 (EffectPosition.index position))
                "sequence", JsonValue.Integer(Sequence.value (EffectPosition.sequence position))
            ]

    let private readEffectPosition =
        function
        | JsonValue.Object [ "effectIndex", JsonValue.Integer index
                             "sequence", JsonValue.Integer sequence ] when
            index >= 0L && index <= int64 Int32.MaxValue
            ->
            Sequence.create sequence
            |> Option.bind (fun sequence -> EffectPosition.create sequence (int index))
        | _ -> None

    let encodePeopleHistory installation (actor: ActorId option) position =
        encode
            installation
            [
                "actor",
                actor
                |> Option.map (ActorId.format >> JsonValue.String)
                |> Option.defaultValue JsonValue.Null
                "after", effectPosition position
                "kind", JsonValue.String "PEOPLE_HISTORY"
            ]

    let decodePeopleHistory installation (actor: ActorId option) token =
        let expected =
            actor
            |> Option.map (ActorId.format >> JsonValue.String)
            |> Option.defaultValue JsonValue.Null

        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "actor", target
                                 "after", position
                                 "kind", JsonValue.String "PEOPLE_HISTORY" ] when target = expected ->
                readEffectPosition position
            | _ -> None)
            token

    let encodeReminders installation scope due id =
        encode
            installation
            [
                "kind", JsonValue.String "REMINDERS"
                "v", JsonValue.Integer 1L
                "scope", JsonValue.String scope
                "due", JsonValue.String(CalendarDate.format due)
                "reminderId", JsonValue.String(ReminderId.format id)
            ]

    let decodeReminders installation scope token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "due", JsonValue.String due
                                 "kind", JsonValue.String "REMINDERS"
                                 "reminderId", JsonValue.String id
                                 "scope", JsonValue.String expected
                                 "v", JsonValue.Integer 1L ] when expected = scope ->
                match CalendarDate.parse due, uuid ReminderId.create id with
                | Ok due, Some id -> Some(due, id)
                | _ -> None
            | _ -> None)
            token

    let private changeRange =
        function
        | None -> JsonValue.Null
        | Some range ->
            let entity, identity =
                match range.Entity with
                | ChangeEntity.Case -> "CASE", None
                | ChangeEntity.Work -> "WORK", None
                | ChangeEntity.Reminder id -> "REMINDER", Some(ReminderId.format id)
                | ChangeEntity.Party id -> "PARTY", Some(PartyId.format id)

            JsonValue.Object
                [
                    "actualRevision", JsonValue.Integer(Revision.value range.ActualRevision)
                    "entity", JsonValue.String entity
                    "expectedRevision", JsonValue.Integer(Revision.value range.ExpectedRevision)
                    "id",
                    identity |> Option.map JsonValue.String |> Option.defaultValue JsonValue.Null
                ]

    let private readChangeRange =
        function
        | JsonValue.Null -> Some None
        | JsonValue.Object [ "actualRevision", JsonValue.Integer actual
                             "entity", JsonValue.String entity
                             "expectedRevision", JsonValue.Integer expected
                             "id", identity ] ->
            let target =
                match entity, identity with
                | "CASE", JsonValue.Null -> Some ChangeEntity.Case
                | "WORK", JsonValue.Null -> Some ChangeEntity.Work
                | "REMINDER", JsonValue.String raw ->
                    uuid ReminderId.create raw |> Option.map ChangeEntity.Reminder
                | "PARTY", JsonValue.String raw ->
                    uuid PartyId.create raw |> Option.map ChangeEntity.Party
                | _ -> None

            match target, Revision.create expected, Revision.create actual with
            | Some entity, Some expected, Some actual ->
                Some(
                    Some
                        {
                            Entity = entity
                            ExpectedRevision = expected
                            ActualRevision = actual
                        }
                )
            | _ -> None
        | _ -> None

    let encodePayments installation parent position =
        encode
            installation
            [
                "kind", JsonValue.String "CASE_PAYMENTS"
                "caseId", JsonValue.String(CaseId.format parent)
                "selection", JsonValue.String "ACTIVE"
                "order", JsonValue.String "EFFECT_DESC"
                "beforeSequence",
                JsonValue.Integer(Sequence.value (EffectPosition.sequence position))
                "beforeEffect", JsonValue.Integer(int64 (EffectPosition.index position))
            ]

    let decodePayments installation parent token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "beforeEffect", JsonValue.Integer index
                                 "beforeSequence", JsonValue.Integer sequence
                                 "caseId", JsonValue.String id
                                 "kind", JsonValue.String "CASE_PAYMENTS"
                                 "order", JsonValue.String "EFFECT_DESC"
                                 "selection", JsonValue.String "ACTIVE" ] when
                id = CaseId.format parent && index >= 0L && index <= int64 System.Int32.MaxValue
                ->
                Sequence.create sequence
                |> Option.bind (fun sequence -> EffectPosition.create sequence (int index))
            | _ -> None)
            token

    let encodeNotes installation parent position =
        encode
            installation
            [
                "kind", JsonValue.String "CASE_NOTES"
                "caseId", JsonValue.String(CaseId.format parent)
                "before", effectPosition position
            ]

    let decodeNotes installation parent token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "before", position
                                 "caseId", JsonValue.String id
                                 "kind", JsonValue.String "CASE_NOTES" ] when
                id = CaseId.format parent
                ->
                readEffectPosition position
            | _ -> None)
            token

    let encodeTimeline installation scope range position =
        encode
            installation
            [
                "kind", JsonValue.String "CASE_TIMELINE"
                "scope", JsonValue.String scope
                "range", changeRange range
                "before", effectPosition position
            ]

    let decodeTimeline installation scope token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "before", position
                                 "kind", JsonValue.String "CASE_TIMELINE"
                                 "range", range
                                 "scope", JsonValue.String expected ] when expected = scope ->
                match readEffectPosition position, readChangeRange range with
                | Some position, Some range ->
                    Some
                        {
                            BeforePosition = position
                            Range = range
                        }
                | _ -> None
            | _ -> None)
            token

    let encodeDisclosureTrail installation scope throughId (recordedAt: DateTimeOffset, id: int64) =
        encode
            installation
            [
                "kind", JsonValue.String "DISCLOSURE_TRAIL"
                "scope", JsonValue.String scope
                "throughId", JsonValue.Integer throughId
                "beforeId", JsonValue.Integer id
                "beforeInstant",
                JsonValue.String(
                    recordedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                )
            ]

    let decodeDisclosureTrail installation scope token =
        decode
            installation
            MaximumTokenCharacters
            (function
            | JsonValue.Object [ "beforeId", JsonValue.Integer id
                                 "beforeInstant", JsonValue.String recordedAt
                                 "kind", JsonValue.String "DISCLOSURE_TRAIL"
                                 "scope", JsonValue.String expected
                                 "throughId", JsonValue.Integer throughId ] when
                expected = scope && id > 0L && throughId >= id && throughId <= 9007199254740991L
                ->
                instant recordedAt |> Option.map (fun recordedAt -> (recordedAt, id), throughId)
            | _ -> None)
            token
