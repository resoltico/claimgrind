namespace ClaimGrind.Application.Storage

open System
open System.Collections.Generic
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Tasks
open ClaimGrind.RecordFormat
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution

/// Restores a person from authenticated roots and its current projection.
[<RequireQualifiedAccess>]
type internal PrincipalAssociation =
    | NeverBound
    | Former
    | Current of Actor

module internal PersonAcquisition =
    let private corrupt message = raise (RecordCorruptException message)

    /// Shared by every transaction of the process. A kept fold is used only for the ledger entry
    /// it ends at; on any disagreement it is dropped and the person refolded from the first change.
    let folds = PersonFolds(32L * 1024L * 1024L)

    let private changes (tx: ReadTx) id rows =
        task {
            let changes = ResizeArray()

            // Records are hydrated in bounded batches: a fixed number of queries per batch
            // instead of one round trip per accepted change.
            for batch in List.chunkBySize 128 rows do
                let operations =
                    batch
                    |> List.map (
                        DatabaseSession.value<Guid> 2 >> DatabaseSession.admitted OperationId.create
                    )

                let! records =
                    OperationStorage.findMany
                        tx.Connection
                        tx.Cipher
                        operations
                        tx.CancellationToken

                for row, operation in List.zip batch operations do
                    let record, change =
                        Map.tryFind operation records
                        |> Option.bind (fun (record: RetainedOperation) ->
                            record.Changes
                            |> List.tryItem (DatabaseSession.value<int> 3 row)
                            |> Option.map (fun change -> record, change))
                        |> Option.defaultWith (fun () ->
                            corrupt "Person accepting change is absent.")

                    if change.PartId <> ActorId.value id then
                        corrupt "Person accepting change names another part."

                    changes.Add(row, record, change)

            return List.ofSeq changes
        }

    let private acceptedFrom (tx: ReadTx) id (revision: int64) =
        DatabaseSession.rows
            tx.Connection
            "SELECT e.revision,l.entry_hash,l.operation_id,e.effect_index,e.operation_sequence FROM claimgrind.ledger_effects e JOIN claimgrind.ledger l ON l.sequence=e.operation_sequence WHERE e.part_kind='PERSON' AND e.part_id=$1 AND e.revision>=$2 ORDER BY e.revision"
            [| box (ActorId.value id); box revision |]
            tx.CancellationToken

    let private grantVersion version (change: PartChange) =
        match change.Value with
        | PartValue.Person value when not value.Grants.IsEmpty ->
            max version (Sequence.value (EffectPosition.sequence change.Stamp.Position))
        | _ -> version

    let private key (tx: ReadTx) id =
        struct (tx.InstallationId, ActorId.value id)

    /// The kept fold this transaction may extend, and the accepted changes after it.
    let private tail (tx: ReadTx) id =
        task {
            let key = key tx id
            let cached = folds.Find key

            let! rows =
                acceptedFrom tx id (cached |> Option.map _.Revision |> Option.defaultValue 0L)

            match cached, rows with
            | Some fold, first :: rest when
                DatabaseSession.value<int64> 0 first = fold.Revision
                && DatabaseSession.value<byte array> 1 first = fold.EntryHash
                ->
                return Some fold, rest
            | None, rows -> return None, rows
            | Some _, _ ->
                folds.Forget key
                let! rows = acceptedFrom tx id 0L
                return None, rows
        }

    /// Access without the profile, which an erasure must be able to remove.
    let private standing (person: Person) =
        let access = Person.access person

        { access with
            Actor = { access.Actor with Profile = None }
        }

    /// The access a person had just before this ledger sequence.
    let private standingBefore sequence (fold: PersonFold) =
        fold.Standings
        |> List.tryFind (fun (since, _) -> since < sequence)
        |> Option.map snd

    /// The person as complete accepted history defines it, from authenticated records. Each
    /// change is checked against its author's access at that point of the ledger, so the
    /// authors of new changes are folded with the person, in ledger order.
    let private foldedEntry (tx: ReadTx) id =
        task {
            let loaded = Dictionary<ActorId, PersonFold option * _ list>()
            let pending = Queue [ id ]

            while pending.Count > 0 do
                let next = pending.Dequeue()

                if not (loaded.ContainsKey next) then
                    let! start, rows = tail tx next
                    let! changes = changes tx next rows
                    loaded[next] <- (start, changes)

                    for _, (record: RetainedOperation), _ in changes do
                        match record.Root.Header.Authority with
                        | Authority.Actor author when not (loaded.ContainsKey author) ->
                            pending.Enqueue author
                        | _ -> ()

            match loaded[id] with
            | Some fold, [] -> return fold
            | _ ->
                let current = Dictionary<ActorId, PersonFold option>()

                for KeyValue(person, (start, _)) in loaded do
                    current[person] <- start

                let ordered =
                    loaded
                    |> Seq.collect (fun (KeyValue(person, (_, changes))) ->
                        changes |> Seq.map (fun change -> person, change))
                    |> Seq.sortBy (fun (_, (row, _, _)) ->
                        DatabaseSession.value<int64> 4 row, DatabaseSession.value<int> 3 row)

                for person, (row, record, change) in ordered do
                    let sequence = DatabaseSession.value<int64> 4 row

                    let selected =
                        Registry.find record.Root.Structure.Task
                        |> Option.defaultWith (fun () -> corrupt "Person change has no known task.")

                    let author actor =
                        match current.TryGetValue actor with
                        | true, Some fold ->
                            standingBefore sequence fold
                            |> Option.map (fun access ->
                                access.Actor.Principal, AccessView.ofActor (Some access))
                        | _ -> None

                    if Result.isError (Fold.authorize author record selected) then
                        corrupt "Person change was made without its author's authority."

                    let start = current[person]

                    let changed =
                        Person.extend (start |> Option.map _.Person) [ change ]
                        |> Result.defaultWith (fun _ ->
                            corrupt "Person history does not fold to a valid person.")

                    let access = standing changed
                    let standings = start |> Option.map _.Standings |> Option.defaultValue []

                    current[person] <-
                        Some
                            {
                                Revision = DatabaseSession.value<int64> 0 row
                                EntryHash = DatabaseSession.value<byte array> 1 row
                                Person = changed
                                AuthorityVersion =
                                    grantVersion
                                        (start
                                         |> Option.map _.AuthorityVersion
                                         |> Option.defaultValue 0L)
                                        change
                                Standings =
                                    match standings with
                                    | (_, last) :: _ when last = access -> standings
                                    | _ -> (sequence, access) :: standings
                            }

                // What this transaction appended may yet be rolled back; a later one refolds it.
                if not tx.SeesUncommitted then
                    for KeyValue(person, fold) in current do
                        fold |> Option.iter (fun fold -> folds.Keep(key tx person, fold))

                return
                    current[id]
                    |> Option.defaultWith (fun () -> corrupt "Person has no accepted change.")
        }

    let private folded tx id =
        task {
            let! fold = foldedEntry tx id
            return fold.Person
        }

    /// Whether accepted history records any person, which no projection rewrite can hide.
    let anyoneRegistered (tx: ReadTx) =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT EXISTS(SELECT FROM claimgrind.ledger_effects WHERE part_kind='PERSON')"
                    [||]
                    tx.CancellationToken

            return DatabaseSession.value<bool> 0 rows.Head
        }

    /// Enabled human installation Owners as accepted history defines them, independent of the
    /// access projections. Candidates are people any accepted change granted or revoked Owner.
    /// The stored grants only select candidates; each is folded from authenticated records, so a
    /// rewritten grant fails authentication or hides an owner. Hiding one lowers the count, which
    /// only makes protectOwner refuse more; full verification reports the rewrite.
    let enabledHumanOwners (tx: ReadTx) =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT DISTINCT part_id FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND jsonb_path_exists(retained,'$.grants[*] ? (@.role == $role)',jsonb_build_object('role',$1::text)) ORDER BY part_id"
                    [| box (Role.token Role.Owner) |]
                    tx.CancellationToken

            let mutable count = 0

            for row in rows do
                let! person =
                    folded
                        tx
                        (DatabaseSession.value<Guid> 0 row
                         |> DatabaseSession.admitted ActorId.create)

                if Access.isEnabledHumanOwner (Person.access person) then
                    count <- count + 1

            return count
        }

    let private personChecked (tx: ReadTx) id =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT principal_kind,issuer,subject,enabled,display_name,contact,revision,display_name_search,contact_search,principal_key,digest_email,credential_generation,credential_cutoff FROM claimgrind.actors WHERE actor_id=$1"
                    [| box (ActorId.value id) |]
                    tx.CancellationToken

            match rows with
            | [] -> return None
            | [ row ] ->
                let kind =
                    DatabaseSession.value<string> 0 row
                    |> Vocabulary.tryParse PrincipalKind.vocabulary
                    |> Option.defaultWith (fun () -> corrupt "Person principal kind is invalid.")

                let principal =
                    PrincipalKey.ofKind
                        kind
                        (DatabaseSession.value<string> 1 row)
                        (DatabaseSession.value<string> 2 row)
                    |> Result.defaultWith (fun _ -> corrupt "Person principal is invalid.")

                if DatabaseSession.value<string> 9 row <> PrincipalKey.naturalKey principal then
                    corrupt "Person principal key disagrees with its identity."

                let profile =
                    Projections.profileWithDigest
                        (DatabaseSession.optional<string> 4 row)
                        (DatabaseSession.optional<string> 5 row)
                        (DatabaseSession.optional<string> 10 row)

                let actor =
                    {
                        Actor.ActorId = id
                        Principal = principal
                        Enabled = DatabaseSession.value<bool> 3 row
                        Profile = profile
                    }

                let revision =
                    DatabaseSession.value<int64> 6 row |> DatabaseSession.admitted Revision.create

                let! grantRows =
                    DatabaseSession.rows
                        tx.Connection
                        "SELECT role,case_id,granted_sequence,granted_effect_index FROM claimgrind.grants WHERE actor_id=$1"
                        [| box (ActorId.value id) |]
                        tx.CancellationToken

                let grants =
                    grantRows
                    |> List.map (fun row ->
                        let role =
                            DatabaseSession.value<string> 0 row
                            |> Vocabulary.tryParse Role.vocabulary
                            |> Option.defaultWith (fun () ->
                                corrupt "Person grant role is invalid.")

                        let scope =
                            DatabaseSession.optional<Guid> 1 row
                            |> Option.map (DatabaseSession.admitted CaseId.create >> Scope.Case)
                            |> Option.defaultValue Scope.Installation

                        let sequence =
                            DatabaseSession.value<int64> 2 row
                            |> DatabaseSession.admitted Sequence.create

                        {
                            ActorGrant.Role = role
                            Scope = scope
                        },
                        DatabaseSession.value<int> 3 row
                        |> DatabaseSession.admitted (EffectPosition.create sequence))
                    |> Map.ofList

                if grants.Count <> grantRows.Length then
                    corrupt "Person grant is duplicated."

                let! folded = folded tx id

                let person =
                    Person.restore
                        folded
                        actor
                        revision
                        {
                            CredentialGeneration =
                                DatabaseSession.value<int64> 11 row
                                |> DatabaseSession.admitted Sequence.create
                            CredentialCutoff = DatabaseSession.instant 12 row
                        }
                        grants
                    |> Result.defaultWith (fun _ ->
                        corrupt "Person projection is inconsistent with its accepted history.")

                let _, _, _, _, name, contact =
                    Person.rows person
                    |> Result.defaultWith (fun _ -> corrupt "Person projection is incomplete.")

                if
                    DatabaseSession.optional<string> 7 row <> name
                    || DatabaseSession.optional<string> 8 row <> contact
                then
                    corrupt "Person search columns disagree with its profile."

                return Some person
            | _ -> return corrupt "Person identity is duplicated."
        }


    /// The person with the given ID, verified against the person accepted history records. A
    /// stored row that differs is reported as a divergence once and fails the read.
    let person (tx: ReadTx) id =
        task {
            try
                return! personChecked tx id
            with :? RecordCorruptException as error ->
                SecurityEvents.reportPersonDiverged tx.InstallationId (ActorId.value id)

                return raise error
        }

    let principalOwner (tx: ReadTx) principal =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT part_id FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND upper(natural_key COLLATE \"C\")=$1"
                    [| box ((PrincipalKey.naturalKey principal).ToUpperInvariant()) |]
                    tx.CancellationToken

            match rows with
            | [] -> return None
            | [ row ] ->
                return
                    Some(
                        DatabaseSession.value<Guid> 0 row |> DatabaseSession.admitted ActorId.create
                    )
            | _ -> return corrupt "A natural person key has multiple owners."
        }

    /// The latest sequence whose authenticated change of the person carried grants.
    let authorityVersion (tx: ReadTx) actor =
        task {
            let! fold = foldedEntry tx actor
            return fold.AuthorityVersion
        }

    let reservedKeys (tx: ReadTx) actor =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT lower(natural_key COLLATE \"C\") FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=$1 AND natural_key IS NOT NULL ORDER BY natural_key"
                    [| box (ActorId.value actor) |]
                    tx.CancellationToken

            if rows.IsEmpty then
                corrupt "Actor has no reserved identity."

            return rows |> List.map (DatabaseSession.value<string> 0) |> List.toArray
        }

    let association (tx: ReadTx) principal (current: Actor option) =
        task {
            let! owner = principalOwner tx principal

            return
                match owner, current with
                | None, None -> PrincipalAssociation.NeverBound
                | Some _, None -> PrincipalAssociation.Former
                | Some id, Some actor when actor.Principal = principal && actor.ActorId = id ->
                    PrincipalAssociation.Current actor
                | _ -> corrupt "Current principal binding disagrees with accepted history."
        }

    let principal (tx: ReadTx) principal =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT actor_id,principal_kind,issuer,subject FROM claimgrind.actors WHERE principal_key=$1"
                    [| box (PrincipalKey.naturalKey principal) |]
                    tx.CancellationToken

            match rows with
            | [] -> return None
            | [ row ] ->
                let kind, issuer, subject = PrincipalKey.parts principal

                if
                    DatabaseSession.value<string> 1 row
                    <> Vocabulary.token PrincipalKind.vocabulary kind
                    || DatabaseSession.value<string> 2 row <> issuer
                    || DatabaseSession.value<string> 3 row <> subject
                then
                    corrupt "Principal key refers to a different identity."

                return!
                    person
                        tx
                        (DatabaseSession.value<Guid> 0 row
                         |> DatabaseSession.admitted ActorId.create)
            | _ -> return corrupt "Principal key is duplicated."
        }
