/// Ledger forgery with the runtime database credential. The attacker holds that credential, the
/// installation data key and this source code, and runs code of their choosing against
/// PostgreSQL. They hold no Owner credential, no live credential of the person they attribute an
/// operation to, and not the ledger signing key: they sign with a key of their own. Every forgery
/// here must be refused before it becomes accepted history, and an entry altered without the
/// ledger key must be detected by every reader.
module ClaimGrind.IntegrationTests.LedgerForgeryTests

open System
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private intruder =
    PrincipalKey.human "https://issuer.example/" "ledger-intruder"
    |> Result.defaultWith (string >> invalidOp)

let private count (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection statement parameters token
        return DatabaseSession.value<int64> 0 (List.exactlyOne rows)
    }

let private head (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT sequence FROM claimgrind.ledger_head WHERE singleton"
                [||]
                token

        return DatabaseSession.value<int64> 0 (List.exactlyOne rows)
    }

/// A well-formed P-256 key that is not the installation's ledger key.
let private attackerKey =
    use key =
        Security.Cryptography.ECDsa.Create(Security.Cryptography.ECCurve.NamedCurves.nistP256)

    LedgerSigningKey.admit (key.ExportPkcs8PrivateKeyPem()) |> Option.get

/// The store an attacker builds from the runtime credential and the data key.
let private attackerStore (database: PostgresFixture.Database) =
    LedgerStore(
        database.RuntimeSource,
        database.Installation,
        database.Cipher,
        attackerKey,
        Transactions.timeouts
    )
    :> IStore

/// A forgery either fails or commits. The outcome names what committed, for the negative control.
[<RequireQualifiedAccess>]
type private Forgery =
    | Refused of string
    | Committed of string

/// The record shows an attack refused: the head did not move and, where the forgery committed,
/// nothing reached accepted history.
let private refused (database: PostgresFixture.Database) before (forgery: Forgery) =
    task {
        let! after = head database

        let! verification =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match forgery with
        | Forgery.Refused _ ->
            Expect.equal after before "A refused forgery leaves the ledger head unchanged"
        | Forgery.Committed what ->
            failtestf
                "The runtime credential forged accepted history (%s); head %d -> %d; verify: %A"
                what
                before
                after
                verification
    }

let private attempt (work: unit -> Task<string>) =
    task {
        try
            let! what = work ()
            return Forgery.Committed what
        with
        | :? PostgresException as error -> return Forgery.Refused error.SqlState
        | :? RecordCorruptException as error -> return Forgery.Refused error.Message
    }

/// A submission through the core commits only when its reply is accepted.
let private submitted what (reply: ExecuteReply) =
    match reply.Outcome with
    | ExecuteResult.Accepted _ -> Forgery.Committed what
    | other -> Forgery.Refused(sprintf "%A" other)

let private expectRefusal (forgery: Forgery) (expected: string) =
    match forgery with
    | Forgery.Refused reason ->
        Expect.stringContains reason expected "The forgery is refused by the ledger seal"
    | Forgery.Committed _ -> ()

/// The Administration owner-recovery path without its owner-role admission, on the runtime role.
let private forgeOwnerRecovery
    (database: PostgresFixture.Database)
    (key: LedgerSigningKey)
    (target: ActorId option)
    =
    task {
        let source = database.RuntimeSource

        // The runtime role holds reserve_encryptions; the Administration owner-role check is
        // application code the forger does not run.
        let! reserved =
            EncryptionBudget.reserve
                source
                database.Cipher.Generation
                InstallationCipher.operationAllowance
                token

        Expect.equal reserved (Ok true) "The runtime role reserves encryption budget"

        return!
            DatabaseSession.transaction
                source
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        let! installation, zone = Baseline.requireWithZone connection token

                        use! cipher =
                            Baseline.loadCipher
                                connection
                                installation.InstallationId
                                database.MasterKey
                                token

                        let! _ = Transactions.configure connection Transactions.timeouts token
                        let! head, observed = Transactions.head connection token
                        use encrypting = cipher.ForEncryption InstallationCipher.operationAllowance

                        let tx =
                            LedgerStore.InTransaction(
                                connection,
                                installation,
                                encrypting,
                                key,
                                head,
                                observed,
                                token,
                                ignore
                            )

                        let! person =
                            match target with
                            | Some id -> PersonAcquisition.person tx id
                            | None -> Task.FromResult None

                        let binding =
                            match target, person with
                            | Some id, Some person -> Binding.People(id, person.Revision)
                            | _ -> Binding.PeopleNew Revision.zero

                        let services =
                            Service.create
                                ignore
                                BuildIdentity.current.Version
                                installation.InstallationId
                                (LedgerStore(
                                    source,
                                    installation,
                                    cipher,
                                    key,
                                    Transactions.timeouts
                                )
                                :> IStore)
                                (BusinessCalendar.calendar
                                    installation.BusinessTimeZone
                                    (BusinessCalendar.civilTime zone))
                                intruder

                        let operation =
                            Transactions.operationId observed |> OperationId.create |> Option.get

                        let! verdict =
                            OperationService.recoverOwnerInTransaction
                                services
                                tx
                                operation
                                binding
                                (if person.IsNone then Some "Synthetic intruder" else None)

                        match verdict with
                        | Verdict.Proceed _ ->
                            do! DatabaseSession.commit transaction token
                            return "operator people.recoverOwner for the intruder"
                        | other -> return failtestf "The forged recovery was not decided: %A" other
                    })
    }

let private forgedOperatorRecovery (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! _ = bootstrap fixture
        let! _ = verified database
        let! before = head database

        let! forgery =
            attempt (fun () ->
                task {
                    let! what = forgeOwnerRecovery database attackerKey None

                    let! owners =
                        count
                            database
                            "SELECT count(*) FROM claimgrind.grants g JOIN claimgrind.actors a USING (actor_id) WHERE g.role='OWNER' AND a.principal_key=$1"
                            [| box (PrincipalKey.naturalKey intruder) |]

                    return $"{what}; intruder Owner grants: {owners}"
                })

        do! refused database before forgery
        // The operator append is not granted to the runtime, before any seal check.
        expectRefusal forgery "42501"
    }

/// A runtime process that also holds the ledger key (the Web composition today) still cannot
/// append operator authority: the operator append is granted to administration only, and the
/// application append refuses an operation without an acting person.
let private keyedOperatorRecovery (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! _ = bootstrap fixture
        let! _ = verified database
        let! before = head database

        let! forgery =
            attempt (fun () -> forgeOwnerRecovery database database.LedgerKey None)

        do! refused database before forgery
        expectRefusal forgery "42501"

        let runtimeRole =
            NpgsqlConnectionStringBuilder(database.RuntimeSource.ConnectionString).Username
            |> nonNull

        let! appended =
            count
                database
                "SELECT count(*) FROM claimgrind.ledger WHERE session_role=$1"
                [| box runtimeRole |]

        Expect.equal appended 0L "The runtime role appended nothing"

        let! bootstrapRole =
            count
                database
                "SELECT count(*) FROM claimgrind.ledger WHERE sequence=1 AND session_role='claimgrind_admin'"
                [||]

        Expect.equal bootstrapRole 1L "The bootstrap entry records the administration login"
    }

let private forgedClientOperation (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture
        let! _ = verified database
        let! before = head database

        // The owner's principal is all the attacker asserts; no live owner credential is used.
        let impersonated =
            Service.create
                ignore
                BuildIdentity.current.Version
                fixture.InstallationId
                (attackerStore database)
                fixture.Calendar
                fixture.Owner

        ignore owner

        let! reply =
            ApprovedService.executeSubmission
                impersonated
                (request
                    fixture
                    30
                    "forged-open"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration)))
                token

        let forgery = submitted "case.open attributed to the Owner" reply
        do! refused database before forgery
        expectRefusal forgery "Integrity"
    }

let private forgedErasure (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let! steward =
            grant
                owner
                (id fixture 39)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward

        let! opened =
            ApprovedService.executeSubmission
                owner
                (request
                    fixture
                    40
                    "erasure-target"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration)))
                token

        let caseId = (caseReceipt (accepted opened)).CaseId
        let! _ = verified database
        let! before = head database
        let store = attackerStore database

        let impersonated =
            Service.create
                ignore
                BuildIdentity.current.Version
                fixture.InstallationId
                store
                fixture.Calendar
                fixture.Owner

        let target = CaseSelector.Id caseId
        let review = reviewedErasureToken store fixture.Owner target

        let! reply =
            ApprovedService.executeSubmission
                impersonated
                (Submissions.createRaw
                    "case.erase"
                    (id fixture 41)
                    (OperationBinding.Case(target, 1L, Some review))
                    Map.empty)
                token

        let! cleared =
            count
                database
                "SELECT count(*) FROM claimgrind.ledger_compartments WHERE owner_kind='FAMILY' AND owner_id=$1 AND payload IS NULL"
                [| box (CaseId.value caseId) |]

        let forgery =
            submitted
                $"case.erase attributed to the Owner; cleared private compartments: {cleared}"
                reply

        do! refused database before forgery
        expectRefusal forgery "Integrity"
        Expect.equal cleared 0L "A refused erasure clears no private compartment"
    }

/// An attacker with superuser access re-signs an accepted entry with their own key. The entry hash
/// and chain are unchanged, so only the signature distinguishes it.
let private resignedEntry (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let! opened =
            ApprovedService.executeSubmission
                owner
                (request
                    fixture
                    50
                    "resigned"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration)))
                token

        accepted opened |> ignore
        let! _ = verified database
        let! last = head database
        let sequence = Sequence.create last |> Option.get
        let! original = row database sequence

        do!
            guardedSql
                database
                "UPDATE claimgrind.ledger SET signature=$2 WHERE sequence=$1"
                [| box last; box (attackerKey.Sign(EntryHash.toBytes original.Root.Hash)) |]

        let! verification =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match verification with
        | VerificationResult.Diverged divergence ->
            Expect.equal
                divergence.Finding
                VerificationFinding.Signature
                "Verify names the signature"

            Expect.equal divergence.Sequence (Some sequence) "Verify names the re-signed entry"
        | other -> failtestf "Verify accepted a re-signed entry: %A" other

        // Every hydration of ledger history goes through this read and fails closed.
        let! hydrated =
            task {
                try
                    let! _ = row database sequence
                    return None
                with :? LedgerSignatureException as error ->
                    return Some error.Message
            }

        Expect.isSome hydrated "Reading a re-signed entry fails closed"
    }

/// The owner credential and data key alone do not append: an operator append needs the pinned
/// signing key, while read-only administration needs none.
let private administrationKey (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture
        do! enterMaintenance database
        let! before = head database

        let recoverWith (administration: Administration) =
            task {
                try
                    let! _ =
                        administration.RecoverOwner(
                            {
                                Principal = intruder
                                ActorId = None
                                Name = Some "Synthetic intruder"
                            },
                            token
                        )

                    return None
                with error ->
                    return Some(Administration.ClassifyFailure(false, CommitWatch(), error))
            }

        use unsigned =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey
            )

        let! status = unsigned.Status token
        ignore status
        let! missing = recoverWith unsigned

        Expect.equal
            missing
            (Some(AdministrationFailure.Fault OperatorFault.LedgerKeyFileRequired))
            "Recovery without the ledger key is refused"

        use foreign =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                attackerKey
            )

        let! mismatched = recoverWith foreign

        Expect.equal
            mismatched
            (Some(AdministrationFailure.Fault OperatorFault.LedgerKeyMismatch))
            "Recovery with a foreign key is refused"

        let! after = head database
        Expect.equal after before "Refused recoveries append nothing"
    }

/// Independent known-answer vectors: RFC 4231 test cases 1 and 2.
let private sealVectors (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT claimgrind.hmac_sha256(decode(repeat('0b',20),'hex'),convert_to('Hi There','UTF8')),claimgrind.hmac_sha256(convert_to('Jefe','UTF8'),convert_to('what do ya want for nothing?','UTF8'))"
                [||]
                token

        let row = List.exactlyOne rows

        Expect.equal
            (Convert.ToHexStringLower(DatabaseSession.value<byte array> 0 row))
            "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7"
            "RFC 4231 test case 1"

        Expect.equal
            (Convert.ToHexStringLower(DatabaseSession.value<byte array> 1 row))
            "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
            "RFC 4231 test case 2"
    }

/// A runtime configured with a key other than the pinned one refuses to open.
let private mismatchedKey (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture
        let! _ = verified database

        let! accepted =
            Runtime.openConnection
                (PostgresFixture.runtimeConnectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        match accepted with
        | Ok runtime -> (runtime :> IDisposable).Dispose()
        | Error other -> failtestf "The pinned ledger key must open the runtime: %A" other

        let! opened =
            Runtime.openConnection
                (PostgresFixture.runtimeConnectionString database)
                database.MasterKey
                attackerKey
                token

        match opened with
        | Error RuntimeOpenFault.LedgerKeyMismatch -> ()
        | Ok runtime ->
            (runtime :> IDisposable).Dispose()
            failtest "A runtime with a foreign ledger key opened"
        | Error other -> failtestf "Expected LedgerKeyMismatch, received %A" other
    }

/// An owner-level attacker without the master key repins the ledger key to its own and re-signs
/// every entry, so signatures alone would accept the history. The wrapped data key authenticates the
/// pinned key, so the data key no longer opens and nothing is served.
let private repinnedKey (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture
        // Only this deliberate trigger bypass uses the superuser.
        use! corruptor = database.SuperuserSource.OpenConnectionAsync()
        use! transaction = corruptor.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute
                corruptor
                "SET LOCAL session_replication_role=replica"
                [||]
                token

        let! entries =
            DatabaseSession.rows
                corruptor
                "SELECT sequence, entry_hash FROM claimgrind.ledger ORDER BY sequence"
                [||]
                token

        for entry in entries do
            let! _ =
                DatabaseSession.execute
                    corruptor
                    "UPDATE claimgrind.ledger SET signature=$2 WHERE sequence=$1"
                    [|
                        box (DatabaseSession.value<int64> 0 entry)
                        box (attackerKey.Sign(DatabaseSession.value<byte array> 1 entry))
                    |]
                    token

            ()

        let! changed =
            DatabaseSession.execute
                corruptor
                "UPDATE claimgrind.installation SET ledger_public_key=$1"
                [| box attackerKey.PublicKey |]
                token

        Expect.equal changed 1 "The owner-level attacker replaced the pinned key"
        do! transaction.CommitAsync(token)

        for key, name in
            [ attackerKey, "the attacker's key"; PostgresFixture.ledgerKey, "the real key" ] do
            let! opened =
                Runtime.openConnection
                    (PostgresFixture.runtimeConnectionString database)
                    database.MasterKey
                    key
                    token

            match opened with
            | Error RuntimeOpenFault.DataKeyInvalid -> ()
            | Ok runtime ->
                (runtime :> IDisposable).Dispose()
                failtestf "A repinned, re-signed ledger opened the runtime with %s" name
            | Error other -> failtestf "Expected DataKeyInvalid with %s, received %A" name other
    }

/// An entry records the login that appended it. A rewritten login is its own finding, and the
/// appends refuse any login but the one their authority uses.
let private rewrittenAttribution (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let! opened =
            ApprovedService.executeSubmission
                owner
                (request
                    fixture
                    51
                    "attribution"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration)))
                token

        accepted opened |> ignore
        let! _ = verified database
        let! last = head database
        let sequence = Sequence.create last |> Option.get

        do!
            guardedSql
                database
                "UPDATE claimgrind.ledger SET session_role='claimgrind_admin' WHERE sequence=$1"
                [| box last |]

        let! verification =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match verification with
        | VerificationResult.Diverged divergence ->
            Expect.equal
                divergence.Finding
                VerificationFinding.LedgerAttribution
                "Verify names the rewritten attribution"

            Expect.equal divergence.Sequence (Some sequence) "Verify names the rewritten entry"
        | other -> failtestf "Verify accepted a rewritten attribution: %A" other

        let refusal statement =
            task {
                use! connection = database.SuperuserSource.OpenConnectionAsync()

                try
                    let! _ = DatabaseSession.execute connection statement [||] token
                    return None
                with :? PostgresException as error ->
                    return Some(error.SqlState, error.MessageText)
            }

        let! application =
            refusal
                "SELECT claimgrind.append_operation(NULL,NULL,NULL,NULL,NULL,NULL,'00000000-0000-4000-8000-000000000001',NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)"

        let! operator =
            refusal
                "SELECT claimgrind.append_operator_operation(NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)"

        Expect.equal
            application
            (Some("CC004", "application operations append through the runtime login"))
            "The application append refuses any login but the runtime login"

        Expect.equal
            operator
            (Some("CC004", "operator operations append through the administration login"))
            "The operator append refuses any login but the administration login"
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL ledger forgery with the runtime credential"
        [
            testCaseAsync
                "an operator owner recovery appended by the runtime role is refused"
                (run forgedOperatorRecovery)
            testCaseAsync
                "an operator owner recovery by a runtime holding the ledger key is refused"
                (run keyedOperatorRecovery)
            testCaseAsync
                "a client operation attributed to the Owner by the runtime role is refused"
                (run forgedClientOperation)
            testCaseAsync
                "an erasure attributed to the Owner by the runtime role is refused"
                (run forgedErasure)
            testCaseAsync
                "an entry re-signed with a foreign key fails verification and reads"
                (run resignedEntry)
            testCaseAsync
                "a runtime configured with a foreign ledger key does not open"
                (run mismatchedKey)
            testCaseAsync
                "operator appends need the pinned ledger key and status needs none"
                (run administrationKey)
            testCaseAsync
                "the storage seal function computes RFC 4231 HMAC-SHA-256"
                (run sealVectors)
            testCaseAsync
                "a ledger key repinned and re-signed without the master key does not open"
                (run repinnedKey)
            testCaseAsync
                "a rewritten appending login is its own finding and appends check their login"
                (run rewrittenAttribution)
        ]
