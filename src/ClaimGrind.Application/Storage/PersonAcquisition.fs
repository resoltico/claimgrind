namespace ClaimGrind.Application.Storage

open System
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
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

    [<NoComparison>]
    type private Fold =
        {
            Revision: int64
            Sequence: int64
            Operation: Guid
            Person: Person
            /// The latest sequence at which an authenticated change of this person carried grants.
            AuthorityVersion: int64
        }

    /// Folds by installation and person at the latest accepted revision they cover. Accepted
    /// records are append-only, so a later revision extends a cached fold; any disagreement at
    /// the cached revision discards it and refolds from the first change. The bound keeps memory
    /// proportional to the people active since the last reset, not to history length.
    let private folds =
        Collections.Concurrent.ConcurrentDictionary<struct (Guid * Guid), Fold>()

    let private foldCapacity = 16384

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
                    let change =
                        Map.tryFind operation records
                        |> Option.bind (fun record ->
                            record.Changes |> List.tryItem (DatabaseSession.value<int> 3 row))
                        |> Option.defaultWith (fun () ->
                            corrupt "Person accepting change is absent.")

                    if change.PartId <> ActorId.value id then
                        corrupt "Person accepting change names another part."

                    changes.Add change

            return List.ofSeq changes
        }

    let private acceptedFrom (tx: ReadTx) id (revision: int64) =
        DatabaseSession.rows
            tx.Connection
            "SELECT e.revision,e.operation_sequence,l.operation_id,e.effect_index FROM claimgrind.ledger_effects e JOIN claimgrind.ledger l ON l.sequence=e.operation_sequence WHERE e.part_kind='PERSON' AND e.part_id=$1 AND e.revision>=$2 ORDER BY e.revision"
            [| box (ActorId.value id); box revision |]
            tx.CancellationToken

    /// The person as complete accepted history defines it, from authenticated records.
    let private grantVersion version (change: PartChange) =
        match change.Value with
        | PartValue.Person value when not value.Grants.IsEmpty ->
            max version (Sequence.value (EffectPosition.sequence change.Stamp.Position))
        | _ -> version

    let private foldedEntry (tx: ReadTx) id =
        task {
            let key = struct (tx.InstallationId, ActorId.value id)

            let cached =
                match folds.TryGetValue key with
                | true, fold -> Some fold
                | _ -> None

            let! rows =
                acceptedFrom tx id (cached |> Option.map _.Revision |> Option.defaultValue 0L)

            let! start, rows =
                match cached, rows with
                | Some fold, first :: rest when
                    DatabaseSession.value<int64> 0 first = fold.Revision
                    && DatabaseSession.value<int64> 1 first = fold.Sequence
                    && DatabaseSession.value<Guid> 2 first = fold.Operation
                    ->
                    Threading.Tasks.Task.FromResult(Some fold, rest)
                | None, rows -> Threading.Tasks.Task.FromResult(None, rows)
                | Some _, _ ->
                    folds.TryRemove key |> ignore

                    task {
                        let! rows = acceptedFrom tx id 0L
                        return None, rows
                    }

            match start, rows with
            | Some fold, [] -> return fold
            | _ ->
                let! changes = changes tx id rows

                let person =
                    Person.extend (start |> Option.map _.Person) changes
                    |> Result.defaultWith (fun _ ->
                        corrupt "Person history does not fold to a valid person.")

                let last = List.last rows

                if folds.Count >= foldCapacity then
                    folds.Clear()

                let fold =
                    {
                        Revision = DatabaseSession.value<int64> 0 last
                        Sequence = DatabaseSession.value<int64> 1 last
                        Operation = DatabaseSession.value<Guid> 2 last
                        Person = person
                        AuthorityVersion =
                            changes
                            |> List.fold
                                grantVersion
                                (start |> Option.map _.AuthorityVersion |> Option.defaultValue 0L)
                    }

                folds[key] <- fold
                return fold
        }

    let private folded tx id =
        task {
            let! fold = foldedEntry tx id
            return fold.Person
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

    let person (tx: ReadTx) id =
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
