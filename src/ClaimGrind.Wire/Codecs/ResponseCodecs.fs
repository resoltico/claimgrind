namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json
open System
open System.Globalization

module ResponseCodecs =
    open Codec
    open ResponseScalars

    let actorRef = ActorCodecs.actorRef

    let private principal = PrincipalCodecs.key

    let grantScope =
        Codec.tagged
            "GrantScope"
            [
                Codec.unitVariant "INSTALLATION" GrantScope.Installation
                Codec.variant
                    "CASE"
                    (fun (id, reference) -> GrantScope.Case(id, reference))
                    (function
                    | GrantScope.Case(id, reference) -> Some(id, reference)
                    | _ -> None)
                    (Codec.record (fun id reference -> id, reference)
                     |> Codec.field "caseId" fst caseId
                     |> Codec.field "caseReference" snd caseReference)
            ]
        |> Codec.vocabulary "scope"

    let private group group create values =
        CaseFields.ofGroup group
        |> List.map (fun field ->
            let declaration = BusinessField.describe field
            let value = CaseFieldCodecs.scalar declaration.Kind

            let value =
                if declaration.AllowsAbsence then
                    nullable value
                else
                    value |> map Some Option.get

            field, declaration.Key, declaration.AllowsAbsence, value)
        |> Codec.fieldMapWithPresence
        |> interpret
            (fun path fields ->
                fields
                |> Map.toList
                |> List.choose (fun (field, value) ->
                    value |> Option.map (fun value -> field, value))
                |> create
                |> Result.mapError (fun reason -> { Path = path; Reason = reason }))
            (values >> List.map (fun (field, value) -> field, Some value) >> Map.ofList)

    let private registration =
        group RecordGroup.Registration Registration.create Registration.values

    let private decision = group RecordGroup.Decision Decision.create Decision.values

    let financialPosition = ClaimGrind.ValueFormat.FinancialCodecs.position decision

    let caseFields =
        (record (fun handling registration finance ->
            {
                CaseFields.Handling = handling
                Registration = registration
                Finance = finance
            })
        : Fields<CaseFields, _>)
        |> field "handling" _.Handling ClaimGrind.ValueFormat.HandlingCodecs.value
        |> field "registration" _.Registration registration
        |> field "finance" _.Finance financialPosition
        |> build
        |> named "CaseFields"

    let liveState =
        let fields = record id |> field "fields" id caseFields

        tagged
            "LiveCase"
            [
                variant
                    "ACTIVE"
                    LiveCase.Active
                    (function
                    | LiveCase.Active value -> Some value
                    | _ -> None)
                    fields
                variant
                    "VOIDED"
                    LiveCase.Voided
                    (function
                    | LiveCase.Voided value -> Some value
                    | _ -> None)
                    fields
            ]

    let caseState =
        CaseStateCodecs.state "CaseState" (record id |> field "fields" id caseFields)

    let caseSnapshot =
        (record (fun id reference revision view ->
            {
                CaseSnapshot.CaseId = id
                Reference = reference
                Revision = revision
                State = view
            })
        : Fields<CaseSnapshot, _>)
        |> field "caseId" _.CaseId caseId
        |> field (BusinessField.key BusinessField.CaseReference) _.Reference caseReference
        |> field "revision" _.Revision positiveRevision
        |> field "state" _.State caseState
        |> build
        |> named "CaseSnapshot"

    let private historyAccess = VocabularyCodec.create HistoryAccess.vocabulary

    let private peopleKind = TaskVocabulary.forSubject ActSubject.People
    let private maximumInstallationOffers = 1 + TaskVocabulary.count ActSubject.People

    let private profileInput =
        (record (fun name contact email ->
            {
                ActorProfileInput.DisplayName = name
                Contact = contact
                DigestEmail = email
            })
        : Fields<ActorProfileInput, _>)
        |> field "displayName" _.DisplayName text
        |> field "contact" _.Contact (nullable text)
        |> optionalField "digestEmail" _.DigestEmail text
        |> build
        |> named "ActorProfileInput"

    let private dateValue =
        date
        |> map
            (fun value ->
                DateOnly.ParseExact(value, CalendarDate.ExactFormat, CultureInfo.InvariantCulture))
            (fun value -> value.ToString("O", CultureInfo.InvariantCulture))

    let registerMaintenance =
        (record RegisterMaintenance.create: Fields<RegisterMaintenance, _>)
        |> field "generation" _.Generation (integer 0L SafeInteger.Maximum)
        |> field "pauseId" _.PauseId (nullable uuid)
        |> build
        |> named "RegisterMaintenance"

    let private caseAdviceTask =
        VocabularyCodec.select
            (fun id -> List.contains id CaseAdvice.taskIds)
            TaskVocabulary.vocabulary

    let private blockedCaseAct =
        (record (fun act reason ->
            {
                CaseTaskRefusal.Act = act
                Reason = reason
            })
        : Fields<CaseTaskRefusal, _>)
        |> field "act" _.Act caseAdviceTask
        |> field "reason" _.Reason DiagnosticCodecs.caseActAvailability
        |> build
        |> named "CaseTaskRefusal"

    let caseAdvice =
        (record (fun acts history maintenance recommended blocked ->
            acts, history, maintenance, recommended, blocked)
        : Fields<
            TaskId list * HistoryAccess * RegisterMaintenance * TaskId option * CaseTaskRefusal list,
            _
           >)
        |> field
            "acts"
            (fun (acts, _, _, _, _) -> acts)
            (list CaseAdvice.taskIds.Length caseAdviceTask)
        |> field "history" (fun (_, history, _, _, _) -> history) historyAccess
        |> field "maintenance" (fun (_, _, maintenance, _, _) -> maintenance) registerMaintenance
        |> field
            "recommended"
            (fun (_, _, _, recommended, _) -> recommended)
            (nullable caseAdviceTask)
        |> field
            "blocked"
            (fun (_, _, _, _, blocked) -> blocked)
            (list CaseAdvice.taskIds.Length blockedCaseAct)
        |> build
        |> interpret
            (fun path (acts, history, maintenance, recommended, blocked) ->
                CaseAdvice.createDuringMaintenance maintenance acts history blocked
                |> Result.bind (CaseAdvice.withRecommendation recommended)
                |> Result.mapError (fun reason -> { Path = path; Reason = reason }))
            (fun (advice: CaseAdvice) ->
                advice.Acts, advice.History, advice.Maintenance, advice.Recommended, advice.Blocked)
        |> enumPartition (CaseAdvice.taskIds |> List.map TaskId.token) "acts" "blocked" "act"
        |> named "CaseAdvice"

    let caseView =
        (record
            (fun
                id
                reference
                revision
                view
                advice
                assigned
                work
                headline
                attention
                stages
                disposition
                nextReminders
                notes
                parties
                partyOffers
                latestPayments
                paymentPayees
                changedAt
                recordedBy
                family
                erasureReview
                relatedCases ->
                {
                    RelatedCases = defaultArg relatedCases RelatedCaseLinks.empty
                    FamilySequence = family
                    ErasureReviewToken = erasureReview
                    Snapshot =
                        {
                            CaseId = id
                            Reference = reference
                            Revision = revision
                            State = view
                        }
                    Advice = advice
                    Mine = assigned
                    Work = work
                    Headline = headline
                    Attention = attention
                    Stages = stages
                    Disposition = disposition
                    NextReminders = nextReminders
                    Notes = notes
                    Parties = parties
                    PartyOffers = partyOffers |> List.map TaskOffer.Declared
                    LatestPayments = latestPayments
                    PaymentPayees = paymentPayees
                    ChangedAt = changedAt
                    RecordedBy = recordedBy
                })
        : Fields<CaseReadModel, _>)
        |> field "caseId" _.Snapshot.CaseId caseId
        |> field (BusinessField.key BusinessField.CaseReference) _.Snapshot.Reference caseReference
        |> field "revision" _.Snapshot.Revision positiveRevision
        |> field "state" _.Snapshot.State caseState
        |> field "advice" _.Advice caseAdvice
        |> field "mine" _.Mine boolean
        |> field "work" _.Work ReadRowCodecs.workView
        |> field "headline" _.Headline (VocabularyCodec.create CaseHeadline.vocabulary)
        |> field
            "attention"
            _.Attention
            (list CaseAttention.all.Length (VocabularyCodec.create CaseAttention.vocabulary))
        |> field "stages" _.Stages CaseStageCodecs.display
        |> field "disposition" _.Disposition (nullable CaseStateCodecs.disposition)
        |> field
            "nextReminders"
            _.NextReminders
            (list Paging.MaximumPageSize WorkCodecs.reminderRead)
        |> field "notes" _.Notes WorkCodecs.notes
        |> field "parties" _.Parties (list PartyContent.MaximumCurrent WorkCodecs.party)
        |> field
            "partyActs"
            (fun value -> value.PartyOffers |> List.map TaskOffer.id)
            (list 1 (TaskVocabulary.forSubject ActSubject.Party))
        |> field
            "latestPayments"
            _.LatestPayments
            (list PaymentPaging.PreviewLimit PaymentCodecs.entry)
        |> field
            "paymentPayees"
            _.PaymentPayees
            (list PaymentPaging.PreviewLimit PaymentCodecs.payee)
        |> field "changedAt" _.ChangedAt instant
        |> field "recordedBy" _.RecordedBy ActorCodecs.actorRef
        |> field "familySequence" _.FamilySequence ResponseScalars.sequence
        |> optionalField
            "erasureReviewToken"
            _.ErasureReviewToken
            ClaimGrind.ValueFormat.BindingCodecs.erasureReviewToken
        |> optionalField
            "relatedCases"
            (fun reply ->
                if reply.RelatedCases = RelatedCaseLinks.empty then
                    None
                else
                    Some reply.RelatedCases)
            WorkCodecs.relatedCases
        |> build
        |> named "CaseView"

    let installationOffer =
        let editable =
            let opening = TaskDeclarations.describe "case.open" |> _.EditableInputs

            Vocabulary.define TaskInputId.vocabularyName TaskInputId.all TaskInputId.token
            |> VocabularyCodec.select (fun input -> List.contains input opening)
            |> list opening.Length

        tagged
            "InstallationOffer"
            [
                variant
                    "case.open"
                    InstallationOffer.Open
                    (function
                    | InstallationOffer.Open value -> Some value
                    | _ -> None)
                    (record id |> field "editable" id editable)
                variant
                    "PEOPLE_ACT"
                    InstallationOffer.PeopleAct
                    (function
                    | InstallationOffer.PeopleAct act -> Some act
                    | _ -> None)
                    (record id |> field "act" id peopleKind)
            ]

    let private runtimeFields =
        (record (fun version date zone observed ->
            {
                RuntimeContext.ProductVersion = version
                Basis =
                    {
                        ObservedAt = observed
                        BusinessDate = date
                        TimeZoneId = zone
                    }
            })
        : Fields<RuntimeContext, _>)
        |> field "productVersion" _.ProductVersion nonempty
        |> field "businessDate" (fun value -> value.Basis.BusinessDate) dateValue
        |> field "timeZone" (fun value -> value.Basis.TimeZoneId) nonempty
        |> field "observedAt" (fun value -> value.Basis.ObservedAt) instant

    let runtimeContext = runtimeFields |> build |> named "RuntimeContext"

    let private contextActor =
        (record (fun identity assigned -> identity, assigned): Fields<ActorId * bool, _>)
        |> field "actorId" fst actorId
        |> field "hasScopedCases" snd boolean

    let private actorRoleSummary =
        (record (fun role installation count ->
            {
                ActorRoleSummary.Role = role
                Installation = installation
                CaseCount = count
            })
        : Fields<ActorRoleSummary, _>)
        |> field "role" _.Role (VocabularyCodec.create Role.vocabulary)
        |> field "installation" _.Installation boolean
        |> field "caseCount" _.CaseCount (integer 0L SafeInteger.Maximum)
        |> build
        |> named "ActorRoleSummary"

    let private actorContextFields =
        (record
            (fun
                installation
                runtime
                capabilities
                views
                offers
                (identity, assigned)
                maintenance
                self
                issuer
                roles
                authorityVersion ->
                {
                    ActorContext.Issuer = issuer
                    Roles = roles
                    AuthorityVersion = authorityVersion
                    InstallationId = installation
                    Self = self
                    Maintenance = maintenance
                    ActorId = identity
                    Runtime = runtime
                    Capability = capabilities
                    View = views
                    Offers = offers
                    HasScopedCases = assigned
                })
        : Fields<ActorContext, _>)
        |> field "installationId" _.InstallationId uuid
        |> flatten _.Runtime runtimeFields
        |> field
            "capabilities"
            _.Capability
            (list 16 (VocabularyCodec.create Capability.vocabulary))
        |> field "views" _.View (list 3 (VocabularyCodec.create View.vocabulary))
        |> field "offers" _.Offers (list maximumInstallationOffers installationOffer)
        |> flatten (fun context -> context.ActorId, context.HasScopedCases) contextActor
        |> field "maintenance" _.Maintenance registerMaintenance
        |> field "self" _.Self ActorCodecs.actorRef
        |> field "issuer" _.Issuer PrincipalCodecs.issuer
        |> field "roles" _.Roles (list Role.all.Length actorRoleSummary)
        |> field "authorityVersion" _.AuthorityVersion (integer 0L SafeInteger.Maximum)

    let actorContext = actorContextFields |> build |> named "ActorContext"

    let requesterClaims =
        let hint =
            partyName
            |> restrict
                (Schema.String(None, None, Some 1, Some PartyName.MaximumCharacters, None))
                (fun path value -> (boundedText 1 PartyName.MaximumCharacters).Validate path value)
            |> refine (PartyName.admit >> Result.isOk)

        (record (fun name username email verified ->
            RequesterClaims.admit
                (name |> Option.map PartyName.format)
                (username |> Option.map PartyName.format)
                (email |> Option.map PartyName.format)
                verified)
        : Fields<RequesterClaims, _>)
        |> optionalField "name" _.Name hint
        |> optionalField "preferredUsername" _.PreferredUsername hint
        |> optionalField "email" _.Email hint
        |> field "emailVerified" _.EmailVerified boolean
        |> build
        |> named "RequesterClaims"

    let private unregisteredRequesterFields =
        (record (fun issuer subject claims ->
            {
                UnregisteredRequester.Issuer = issuer
                Subject = subject
                Claims = claims
            })
        : Fields<UnregisteredRequester, _>)
        |> field "issuer" _.Issuer (boundedText 1 PrincipalKey.MaximumIssuerCharacters)
        |> field "subject" _.Subject (boundedText 1 PrincipalKey.MaximumSignInIdCharacters)
        |> field "claims" _.Claims requesterClaims

    let private requesterState =
        tagged
            "RequesterState"
            [
                variant
                    (RequesterKind.token RequesterKind.Active)
                    RequesterState.Active
                    (function
                    | RequesterState.Active value -> Some value
                    | _ -> None)
                    actorContextFields
                variant
                    (RequesterKind.token RequesterKind.NoRoles)
                    RequesterState.NoRoles
                    (function
                    | RequesterState.NoRoles value -> Some value
                    | _ -> None)
                    ((record (fun self installation date zone ->
                        {
                            RequesterWithoutRoles.Self = self
                            InstallationId = installation
                            BusinessDate = date
                            TimeZone = zone
                        })
                     : Fields<RequesterWithoutRoles, _>)
                     |> field "self" _.Self ActorCodecs.actorRef
                     |> field "installationId" _.InstallationId uuid
                     |> field "businessDate" _.BusinessDate dateValue
                     |> field "timeZone" _.TimeZone text)
                variant
                    (RequesterKind.token RequesterKind.Disabled)
                    RequesterState.Disabled
                    (function
                    | RequesterState.Disabled value -> Some value
                    | _ -> None)
                    (record id |> field "self" id ActorCodecs.actorRef)
                variant
                    (RequesterKind.token RequesterKind.NotRegistered)
                    RequesterState.NotRegistered
                    (function
                    | RequesterState.NotRegistered value -> Some value
                    | _ -> None)
                    unregisteredRequesterFields
                variant
                    (RequesterKind.token RequesterKind.AccessPending)
                    RequesterState.AccessPending
                    (function
                    | RequesterState.AccessPending value -> Some value
                    | _ -> None)
                    unregisteredRequesterFields
                unitVariant
                    (RequesterKind.token RequesterKind.FormerIdentity)
                    RequesterState.FormerIdentity
                unitVariant
                    (RequesterKind.token RequesterKind.SignInRequired)
                    RequesterState.SignInRequired
                unitVariant
                    (RequesterKind.token RequesterKind.SecondFactorRequired)
                    RequesterState.SecondFactorRequired
            ]

    let terminationScope =
        (record (fun installation requester observedAt cutoff ->
            {
                SessionTerminationScope.InstallationId = installation
                RequesterKey = requester
                ObservedAt = observedAt
                RetirementCutoff = cutoff
            })
        : Fields<SessionTerminationScope, _>)
        |> field "installationId" _.InstallationId uuid
        |> field "requesterKey" _.RequesterKey (boundedText 36 64)
        |> field "observedAt" _.ObservedAt instant
        |> field "retirementCutoff" _.RetirementCutoff (nullable instant)
        |> build
        |> named "SessionTerminationScope"

    let contextReply =
        record (fun requester scope retryAt ->
            {
                ContextReply.Requester = requester
                TerminationScope = scope
                SignInRetryAt = retryAt
            })
        |> field "requester" _.Requester requesterState
        |> optionalField "terminationScope" _.TerminationScope terminationScope
        |> optionalField "signInRetryAt" _.SignInRetryAt instant
        |> build
        |> named "RequesterContext"

    let private accessRequest =
        (record (fun principal first last claims ->
            {
                AccessRequest.Principal = principal
                FirstSeen = first
                LastSeen = last
                Claims = claims
            })
        : Fields<AccessRequest, _>)
        |> field "principal" _.Principal principal
        |> field "firstSeen" _.FirstSeen instant
        |> field "lastSeen" _.LastSeen instant
        |> field "claims" _.Claims requesterClaims
        |> build
        |> named "AccessRequest"

    let accessRequestsPage =
        (record (fun basis items cursor changed ->
            {
                Basis = basis
                AccessRequestPage.Items = items
                NextCursor = cursor
                ListChanged = changed
            })
        : Fields<AccessRequestPage, _>)
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "items" _.Items (list Paging.MaximumPageSize accessRequest)
        |> field
            "nextCursor"
            _.NextCursor
            (nullable (boundedText 1 Paging.MaximumAccessRequestCursorCharacters))
        |> field "listChanged" _.ListChanged boolean
        |> build
        |> named "AccessRequestPage"

    let private disclosureSelection =
        (record (fun filtered paged order grouping ->
            {
                Filtered = filtered
                Paged = paged
                Order = order
                Grouping = grouping
            })
        : Fields<DisclosureExportSelection, _>)
        |> field "filtered" _.Filtered boolean
        |> field "paged" _.Paged boolean
        |> field "order" _.Order (nullable (VocabularyCodec.create CaseListOrder.vocabulary))
        |> field "grouping" _.Grouping (nullable (VocabularyCodec.create CaseGrouping.vocabulary))
        |> build
        |> named "DisclosureExportSelection"

    let private disclosureExport =
        (record (fun query selection count ->
            {
                DisclosureExport.Query = query
                Selection = selection
                RowCount = count
            })
        : Fields<DisclosureExport, _>)
        |> field "query" _.Query (VocabularyCodec.create DisclosureExportQuery.vocabulary)
        |> field "selection" _.Selection disclosureSelection
        |> field "rowCount" _.RowCount (integer 0L (int64 Int32.MaxValue) |> map int int64)
        |> build
        |> named "DisclosureExport"

    let private disclosurePageEvidence =
        record (fun count cases people -> DisclosurePageEvidence.create count cases people)
        |> field "rowCount" _.RowCount (integer 0L (int64 Int32.MaxValue) |> map int int64)
        |> field "cases" _.Cases (list DisclosurePageEvidence.maximumSubjects caseId)
        |> field "people" _.People (list DisclosurePageEvidence.maximumSubjects actorId)
        |> build
        |> named "DisclosurePageEvidence"

    let private disclosureEvent =
        let attachmentId =
            uuid |> map (AttachmentId.create >> Option.get) AttachmentId.value

        (record (fun actor kind caseId attachment outcome export page ->
            {
                DisclosureEvent.ActorId = actor
                Kind = kind
                CaseId = caseId
                AttachmentId = attachment
                Outcome = outcome
                Export = export
                Page = page
            })
        : Fields<DisclosureEvent, _>)
        |> field "actorId" _.ActorId actorId
        |> field "kind" _.Kind (VocabularyCodec.create DisclosureKind.vocabulary)
        |> field "caseId" _.CaseId (nullable caseId)
        |> field "attachmentId" _.AttachmentId (nullable attachmentId)
        |> field "outcome" _.Outcome (VocabularyCodec.create DisclosureOutcome.vocabulary)
        |> field "export" _.Export (nullable disclosureExport)
        |> optionalField "page" _.Page disclosurePageEvidence
        |> build
        |> named "DisclosureEvent"

    let private recordedDisclosure =
        (record (fun id instant event ->
            {
                RecordedDisclosure.Id = id
                RecordedAt = instant
                Event = event
            })
        : Fields<RecordedDisclosure, _>)
        |> field "id" _.Id (integer 1L JsonValue.MaximumInteger)
        |> field "recordedAt" _.RecordedAt instant
        |> field "event" _.Event disclosureEvent
        |> build
        |> named "RecordedDisclosure"

    let caseRef =
        (record (fun id reference ->
            {
                CaseRef.CaseId = id
                CaseReference = reference
            })
        : Fields<CaseRef, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.CaseReference caseReference
        |> build
        |> named "CaseRef"

    let disclosureTrailPage =
        (record (fun basis items accounts cases cursor ->
            {
                DisclosureTrailPage.Basis = basis
                Items = items
                ActingAccounts = accounts
                ReadableCases = cases
                NextCursor = cursor
            })
        : Fields<DisclosureTrailPage, _>)
        |> field "basis" _.Basis workDateBasis
        |> field "items" _.Items (list Paging.MaximumPageSize recordedDisclosure)
        |> field "actingAccounts" _.ActingAccounts (list Paging.MaximumPageSize actorRef)
        |> field "readableCases" _.ReadableCases (list Paging.MaximumPageSize caseRef)
        |> field
            "nextCursor"
            _.NextCursor
            (nullable (boundedText 1 Paging.MaximumDisclosureTrailCursorCharacters))
        |> build
        |> named "DisclosureTrailPage"

    let position = LedgerCodecs.position

    let private reviewChanges =
        (record (fun lifecycle fields payments balances ->
            {
                CaseReviewChanges.Lifecycle = lifecycle
                Fields = fields
                Payments = payments
                Balances = balances
            })
        : Fields<CaseReviewChanges, _>)
        |> field "lifecycle" _.Lifecycle (nullable LedgerCodecs.lifecycleChange)
        |> field
            "fields"
            _.Fields
            (list (Vocabulary.all BusinessField.vocabulary).Length TimelineCodecs.fieldDifference)
        |> field "payments" _.Payments (list 2 PaymentCodecs.entryDifference)
        |> field "balances" _.Balances (PaymentCodecs.balances 0)
        |> build
        |> named "CaseReviewChanges"

    let reviewFields =
        (record (fun before proposed changes context ->
            {
                AdvisoryReview.Before = before
                Proposed = proposed
                Changes = changes
                Context = context
            })
        : Fields<AdvisoryReview, _>)
        |> field "before" _.Before (nullable caseSnapshot)
        |> field "after" _.Proposed caseSnapshot
        |> field "changes" _.Changes reviewChanges
        |> field "context" _.Context runtimeContext

    let private actorResponsibleCases =
        let lifecycle = CaseListFilter.activeOpen<unit>.Lifecycles |> List.exactlyOne
        let status = CaseListFilter.activeOpen<unit>.Statuses |> List.exactlyOne

        (record (fun count actor _view _lifecycle _status ->
            {
                ActorResponsibleCases.Count = count
                ResponsibleActor = actor
            })
        : Fields<ActorResponsibleCases, _>)
        |> field "count" _.Count (integer 0L SafeInteger.Maximum)
        |> field "responsibleActor" _.ResponsibleActor actorId
        |> field "view" _.View (constant "ALL" |> map (fun () -> CaseView.All) (fun _ -> ()))
        |> field
            "lifecycle"
            _.Lifecycle
            (constant (Lifecycle.token lifecycle) |> map (fun () -> lifecycle) (fun _ -> ()))
        |> field
            "status"
            _.Status
            (constant (CaseStatus.token status) |> map (fun () -> status) (fun _ -> ()))
        |> build
        |> named "ActorResponsibleCases"

    let actorSummary =
        let contact =
            boundedUtf8Text 1 PartyName.MaximumBytes
            |> interpret
                (fun path raw ->
                    ContactText.parse raw
                    |> Result.mapError (fun _ ->
                        {
                            Path = path
                            Reason = "Invalid profile contact."
                        }))
                ContactText.format

        (record (fun actor principal contact responsibleCases state roles ->
            {
                ActorReviewItem.State = state
                Roles = roles
                Actor = actor
                Principal = principal
                Contact = contact
                ResponsibleCases = responsibleCases
            })
        : Fields<ActorReviewItem, _>)
        |> field "actor" _.Actor ActorCodecs.actorRef
        |> field "principal" _.Principal principal
        |> field "contact" _.Contact (nullable contact)
        |> optionalField "responsibleCases" _.ResponsibleCases actorResponsibleCases
        |> field "state" _.State (VocabularyCodec.create AccountState.vocabulary)
        |> field "roles" _.Roles (list Role.all.Length actorRoleSummary)
        |> build
        |> named "ActorReviewItem"

    let internal peopleGrantFields =
        (record (fun v0 v1 -> { ScopedGrant.Role = v0; Scope = v1 }): Fields<ScopedGrant, _>)
        |> field "role" _.Role (VocabularyCodec.create Role.vocabulary)
        |> field "scope" _.Scope grantScope

    let peopleGrant = peopleGrantFields |> build |> named "PeopleGrant"

    let private grantRead =
        (record (fun role scope at by ->
            {
                GrantReadModel.Role = role
                Controls = []
                Scope = scope
                GrantedAt = at
                GrantedBy = by
            })
        : Fields<GrantReadModel, _>)
        |> field "role" _.Role (VocabularyCodec.create Role.vocabulary)
        |> field "scope" _.Scope grantScope
        |> field "grantedAt" _.GrantedAt instant
        |> field "grantedBy" _.GrantedBy ActorCodecs.authorityRef
        |> build
        |> named "GrantReadModel"

    let grantsPage =
        (record (fun basis v0 revision offers seed canTerminate v1 v2 ->
            {
                Basis = basis
                PeopleGrantPage.Actor = v0
                Controls = []
                Revision = revision
                Offers = offers
                ProfileSeed = seed
                CanTerminateSessions = canTerminate
                Items = v1
                NextCursor = v2
            })
        : Fields<PeopleGrantPage, _>)
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "actor" _.Actor actorSummary
        |> field "revision" _.Revision positiveRevision
        |> field "offers" _.Offers (list (TaskVocabulary.count ActSubject.People) peopleKind)
        |> field "profileSeed" _.ProfileSeed (nullable profileInput)
        |> field "canTerminateSessions" _.CanTerminateSessions boolean
        |> field "items" _.Items (list 50 grantRead)
        |> field "nextCursor" _.NextCursor (nullable (boundedText 1 512))
        |> build
        |> named "GrantsPage"

    let actorsPage =
        (record (fun basis v0 v1 ->
            {
                Basis = basis
                ActorReviewPage.Items = v0
                NextCursor = v1
            })
        : Fields<ActorReviewPage, _>)
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "items" _.Items (list 50 actorSummary)
        |> field "nextCursor" _.NextCursor (nullable (boundedText 1 512))
        |> build
        |> named "ActorsPage"

    let logoutHandoff =
        tagged
            "LogoutHandoff"
            [
                variant
                    "PROVIDER"
                    LogoutHandoff.Provider
                    (function
                    | LogoutHandoff.Provider location -> Some location
                    | _ -> None)
                    (record id |> field "location" id nonempty)
                variant
                    "LOCAL_ONLY"
                    LogoutHandoff.LocalOnly
                    (function
                    | LogoutHandoff.LocalOnly reason -> Some reason
                    | _ -> None)
                    (record id
                     |> field "reason" id (VocabularyCodec.create LocalSignOutReason.vocabulary))
            ]

    let session =
        (record (fun v0 v1 v2 v3 ->
            {
                Session.Authenticated = v0
                ContractIdentity = v1
                AntiforgeryToken = v2
                SessionName = v3
            })
        : Fields<Session, _>)
        |> field "authenticated" _.Authenticated (boolean)
        |> field "contractIdentity" _.ContractIdentity digest
        |> field "antiforgeryToken" _.AntiforgeryToken (nullable nonempty)
        |> field "sessionName" _.SessionName (nullable digest)
        |> build
        |> named "Session"

    let caseSummary = ReadRowCodecs.caseSummary

    let private exactCaseReference =
        (record (fun id reference ->
            {
                ExactCaseReference.CaseId = id
                CaseReference = reference
            })
        : Fields<ExactCaseReference, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.CaseReference caseReference
        |> build
        |> named "ExactCaseReference"

    let casesPage =
        (record
            (fun
                items
                next
                offers
                basis
                exact
                wrongReferenceCheckDigits
                authorizedScopeEmpty
                order
                counts
                changed ->
                {
                    Basis = basis
                    Items = items
                    NextCursor = next
                    ListChanged = changed
                    Offers = offers
                    ExactReference = exact
                    WrongReferenceCheckDigits = wrongReferenceCheckDigits
                    Order = order
                    AuthorizedScopeEmpty = authorizedScopeEmpty
                    ViewCounts = counts
                })
        : Fields<CaseSummaryPage, _>)
        |> field "items" _.Items (list 50 caseSummary)
        |> field
            "nextCursor"
            _.NextCursor
            (nullable (boundedText 1 Paging.MaximumCaseCursorCharacters))
        |> field "offers" _.Offers (list maximumInstallationOffers installationOffer)
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "exactReference" _.ExactReference (nullable exactCaseReference)
        |> field "wrongReferenceCheckDigits" _.WrongReferenceCheckDigits boolean
        |> field "authorizedScopeEmpty" _.AuthorizedScopeEmpty boolean
        |> field "order" _.Order (VocabularyCodec.create CaseListOrder.vocabulary)
        |> field "viewCounts" _.ViewCounts (list CaseView.all.Length ViewCountCodecs.caseCount)
        |> field "listChanged" _.ListChanged boolean
        |> build
        |> named "CasesPage"

    let private partyChoice =
        (record (fun id name role ->
            {
                PartyId = id
                Name = name
                Role = role
            })
        : Fields<PartyChoice, _>)
        |> field "partyId" _.PartyId ResponseScalars.partyId
        |> field "name" _.Name (nullable ResponseScalars.partyName)
        |> field "role" _.Role (VocabularyCodec.create PartyRole.vocabulary)
        |> build
        |> named "PartyChoice"

    let partyChoicePage =
        (record (fun basis items next ->
            {
                PartyChoicePage.Basis = basis
                Items = items
                NextCursor = next
            })
        : Fields<PartyChoicePage, _>)
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "items" _.Items (list Paging.MaximumPageSize partyChoice)
        |> field
            "nextCursor"
            _.NextCursor
            (nullable (boundedText 1 Paging.MaximumActorCursorCharacters))
        |> build
        |> named "PartyChoicePage"

    let assigneePage =
        (record (fun caseId revision basis items next ->
            {
                AssigneePage.CaseId = caseId
                WorkRevision = revision
                Basis = basis
                Items = items
                NextCursor = next
            })
        : Fields<AssigneePage, _>)
        |> field "caseId" _.CaseId ResponseScalars.caseId
        |> field "workRevision" _.WorkRevision ResponseScalars.revision
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "items" _.Items (list Paging.MaximumPageSize ActorCodecs.actorRef)
        |> field "nextCursor" _.NextCursor (nullable (boundedText 1 512))
        |> build
        |> named "AssigneePage"
