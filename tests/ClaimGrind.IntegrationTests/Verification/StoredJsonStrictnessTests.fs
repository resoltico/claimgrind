/// The entry hash covers the canonical encoding of what verification decodes from the stored jsonb
/// structure and retained effect values. That is sound only if decoding is strict: whatever an
/// attacker adds or rewrites in those columns must surface as a finding at that entry, and forms
/// PostgreSQL normalizes away must leave the stored value byte-equal.
module ClaimGrind.IntegrationTests.StoredJsonStrictnessTests

open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.IntegrationTests.VerificationSupport

type private Column =
    | Structure
    | Retained

let private target =
    function
    | Structure -> "claimgrind.ledger", "structure", "sequence"
    | Retained -> "claimgrind.ledger_effects", "retained", "operation_sequence"

let private scalar (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection statement parameters token
        return rows |> List.map (DatabaseSession.value<string> 0)
    }

/// The case opening is the last entry; its CASE effect carries a retained value.
let private opened (database: PostgresFixture.Database) =
    task {
        let! _ = populated database
        let! last = scalar database "SELECT max(sequence)::text FROM claimgrind.ledger" [||]
        return int64 (List.exactlyOne last)
    }

let private stored database column (sequence: int64) =
    task {
        let table, name, key = target column

        let! values =
            scalar
                database
                $"SELECT {name}::text FROM {table} WHERE {key}=$1 AND {name} IS NOT NULL ORDER BY 1 LIMIT 1"
                [| box sequence |]

        return List.exactlyOne values
    }

/// Rewrites the first stored value of the column at the entry, bypassing the append-only guard.
let private rewrite database column (sequence: int64) (assignment: string) parameters =
    let table, name, key = target column

    guardedSql
        database
        $"UPDATE {table} SET {name}={assignment} WHERE {key}=$1 AND {name} IS NOT NULL AND ctid=(SELECT ctid FROM {table} WHERE {key}=$1 AND {name} IS NOT NULL ORDER BY {name}::text LIMIT 1)"
        (Array.append [| box sequence |] parameters)

let private detected (database: PostgresFixture.Database) (sequence: int64) label =
    task {
        let! result =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match result with
        | VerificationResult.Diverged divergence ->
            eprintfn "strictness %s: %A at %A" label divergence.Finding divergence.Sequence

            Expect.equal
                divergence.Sequence
                (Sequence.create sequence)
                $"{label} is reported at the rewritten entry"
        | other -> failtestf "%s went undetected: %A" label other
    }

/// The first object member and the first number in a stored value, as jsonb_set paths.
let rec private paths (prefix: string list) (node: JsonNode | null) =
    match node with
    | :? JsonObject as value ->
        [
            for pair in value do
                let path = prefix @ [ pair.Key ]

                match pair.Value with
                | :? JsonObject -> yield "object", path
                | _ -> ()

                yield! paths path pair.Value
        ]
    | :? JsonArray as value ->
        [
            for index in 0 .. value.Count - 1 do
                yield! paths (prefix @ [ string index ]) value[index]
        ]
    | :? JsonValue as value when value.GetValueKind() = System.Text.Json.JsonValueKind.Number ->
        [ "number", prefix ]
    | _ -> []

let private first kind database column sequence =
    task {
        let! text = stored database column sequence

        return
            paths [] (JsonNode.Parse text)
            |> List.tryFind (fst >> (=) kind)
            |> Option.map (snd >> List.toArray)
    }

let private unknownMember column nested =
    fun (database: PostgresFixture.Database) ->
        task {
            let! sequence = opened database

            if nested then
                let! path = first "object" database column sequence

                match path with
                | Some path ->
                    do!
                        rewrite
                            database
                            column
                            sequence
                            (let _, name, _ = target column in
                             $"jsonb_set({name},$2::text[],({name}#>$2::text[])||'{{\"unsigned\":true}}')")
                            [| box path |]
                | None -> failtestf "The stored %A value has no nested object" column
            else
                do!
                    rewrite
                        database
                        column
                        sequence
                        (let _, name, _ = target column in $"{name}||'{{\"unsigned\":true}}'")
                        [||]

            do! detected database sequence $"an unknown member in {column} (nested {nested})"
        }

/// A number written as 1.0 keeps its scale in jsonb; written as 1e0 it is normalized to 1.
let private numberForm column (suffix: string) =
    fun (database: PostgresFixture.Database) ->
        task {
            let! sequence = opened database
            let! path = first "number" database column sequence

            match path with
            | None -> failtestf "The stored %A value has no number" column
            | Some path ->
                let! before = stored database column sequence
                let _, name, _ = target column

                do!
                    rewrite
                        database
                        column
                        sequence
                        $"jsonb_set({name},$2::text[],(({name}#>>$2::text[])||'{suffix}')::jsonb)"
                        [| box path |]

                let! after = stored database column sequence
                eprintfn "strictness number %s at %A: %s -> %s" suffix path before after

                // jsonb keeps a written scale but normalizes an exponent away, so only a kept
                // form can differ from the signed encoding.
                if suffix.StartsWith 'e' then
                    Expect.equal after before "jsonb stores the exponent form as the plain number"
                    let! _ = verified database
                    ()
                else
                    Expect.notEqual after before "jsonb keeps the written scale"
                    do! detected database sequence $"the number form {suffix} in {column}"
        }

/// jsonb keeps the last of duplicate keys, so the stored value has one key, holding the last value.
let private duplicateKey column =
    fun (database: PostgresFixture.Database) ->
        task {
            let! sequence = opened database
            let! before = stored database column sequence
            let key = (JsonNode.Parse before |> nonNull).AsObject() |> Seq.head |> _.Key

            let duplicated =
                before.Substring(0, before.Length - 1)
                + $", \"{key}\": {{\"unsigned\": true}}}}"

            do! rewrite database column sequence "$2::jsonb" [| box duplicated |]
            let! after = stored database column sequence
            let stored = (JsonNode.Parse after |> nonNull).AsObject()

            Expect.equal
                (stored |> Seq.filter (fun pair -> pair.Key = key) |> Seq.length)
                1
                "jsonb keeps one member for a duplicated key"

            Expect.equal
                (stored[key] |> nonNull |> _.ToJsonString())
                """{"unsigned":true}"""
                "jsonb keeps the last value"

            do! detected database sequence $"a duplicated key in {column}"
        }

[<Tests>]
let tests =
    testList
        "stored json strictness"
        [
            for column in [ Structure; Retained ] do
                testCaseAsync
                    $"an unknown top-level member in {column} is a finding"
                    (run (unknownMember column false))

                testCaseAsync
                    $"an unknown nested member in {column} is a finding"
                    (run (unknownMember column true))

                testCaseAsync
                    $"a duplicated key in {column} keeps the last value and is a finding"
                    (run (duplicateKey column))

            // Public effect values hold no numbers: their codecs are vocabulary tokens, booleans,
            // identifiers and lists. Structure carries numbers in its binding and inputs.
            testCaseAsync
                "a number written as 1.0 in Structure is a finding"
                (run (numberForm Structure ".0"))
            testCaseAsync
                "a number written as 1e0 in Structure is stored normalized"
                (run (numberForm Structure "e0"))
        ]
