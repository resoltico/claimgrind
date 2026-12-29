module ClaimGrind.Tests.SchemaTextTests

open System.IO
open System.Text.RegularExpressions
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.TestSupport
open Expecto

let private read name =
    File.ReadAllText(Path.Combine(RepositoryRoot.find (), "db", name))

/// The SQL names in the first column of the inventory; `*` stands for the rest of a name.
let private inventoried (document: string) =
    document.Split '\n'
    |> Seq.filter (fun line -> line.StartsWith "| `")
    |> Seq.collect (fun line -> Regex.Matches(line.Split('|')[1], "`([^`]+)`"))
    |> Seq.map (fun name -> name.Groups[1].Value)
    |> List.ofSeq

let private missing (sql: string) names =
    names
    |> List.filter (fun (name: string) ->
        let pattern =
            name.Split '.'
            |> Array.map (fun part -> @"\b" + (Regex.Escape part).Replace(@"\*", @"\w+") + @"\b")

        pattern |> Array.exists (fun part -> not (Regex.IsMatch(sql, part))))

[<Tests>]
let tests =
    testList
        "schema text"
        [
            testCase "the integrity inventory names only what the schema defines" (fun () ->
                let sql = read "baseline.sql" + read "witness.sql"
                let names = inventoried (read "schema-integrity.md")
                Expect.isNonEmpty names "The inventory names SQL boundaries"

                Expect.equal
                    (missing sql [ "cases_erasure_integrity"; "ledger_guard_*"; "no_such_*" ])
                    [ "no_such_*" ]
                    "An unknown name is found"

                Expect.isEmpty (missing sql names) "Every inventoried name exists")
            // The witness administrator types the reason in SQL, and verify must be able to read it.
            testCase "the witness admits exactly the gap reasons that verify reads" (fun () ->
                let admitted =
                    Regex.Match(read "witness.sql", @"gap_reason IN \(([^)]*)\)").Groups[1].Value

                Expect.equal
                    (Regex.Matches(admitted, "'([A-Z_]+)'")
                     |> Seq.map (fun reason -> reason.Groups[1].Value)
                     |> Set.ofSeq)
                    (Vocabulary.all RestoreGapReason.vocabulary
                     |> List.map RestoreGapReason.token
                     |> Set.ofList)
                    "Both sides know the same reasons")
        ]
