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
            // The lengths that people may enter are the domain's; storage bounds bytes. A time zone's
            // name comes from the system's own list, and the witness owns the limit of a correction's reason,
            // which its administrator types in SQL.
            testCase "storage repeats no limit on the characters of a text" (fun () ->
                let counted sql =
                    Regex.Matches(
                        sql,
                        @"\b(?:char_length|character_length|length)\((\w+)\)\s*(?:BETWEEN|[<>=])"
                    )
                    |> Seq.map (fun found -> found.Groups[1].Value)
                    |> Set.ofSeq

                Expect.equal
                    (counted "CHECK (char_length(name) BETWEEN 1 AND 200)")
                    (set [ "name" ])
                    "A repeated limit is found"

                Expect.equal
                    (counted (read "baseline.sql" + read "witness.sql"))
                    (set [ "business_time_zone"; "reason" ])
                    "No other column counts characters")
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
