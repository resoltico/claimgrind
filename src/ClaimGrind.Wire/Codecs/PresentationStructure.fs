namespace ClaimGrind.Wire

open ClaimGrind.Json
open ClaimGrind.Presentation

/// Relational rendering structure, applied after the child codecs admit all member shapes.
module internal PresentationStructure =
    let private array name value =
        match JsonValue.tryMember name value with
        | Some(JsonValue.Array values) -> values
        | _ -> []

    let private keys values =
        values |> List.choose (JsonValue.tryMember "key")

    let private unique values =
        (List.distinct values).Length = values.Length

    let private fail path explanation =
        Error(Problem.rejected path explanation)

    let arguments path value =
        match value with
        | JsonValue.Array values when keys values |> unique -> Ok()
        | _ -> fail path "Message argument keys must be unique."

    let content path value =
        if JsonValue.tryMember "kind" value <> Some(JsonValue.String "TABLE") then
            Ok()
        else
            let columns = array "columns" value
            let rows = array "rows" value
            let groups = array "groups" value
            let rowKeys = keys rows
            let grouped = groups |> List.collect (array "rowKeys")

            let counts =
                groups
                |> List.forall (fun group ->
                    match
                        JsonValue.tryMember "count" group, JsonValue.tryMember "countKind" group
                    with
                    | Some(JsonValue.Integer count), Some(JsonValue.String _) ->
                        RegionRowGroup.validCount count (array "rowKeys" group).Length
                    | _ -> false)

            let joins text =
                columns
                |> List.choose (fun column ->
                    match JsonValue.tryMember "key" column with
                    | Some(JsonValue.String key) ->
                        let visible =
                            JsonValue.tryMember "prominence" column
                            <> Some(JsonValue.String "DETAIL")

                        let memberValue =
                            if text then
                                JsonValue.tryMember "textJoins" column
                                |> Option.orElseWith (fun () -> JsonValue.tryMember "joins" column)
                            else
                                JsonValue.tryMember "joins" column

                        let target =
                            match memberValue with
                            | Some(JsonValue.String target) -> Some target
                            | _ -> None

                        Some(key, visible, target)
                    | _ -> None)

            if
                unique (keys columns)
                && Column.validJoins (joins false)
                && Column.validJoins (joins true)
                && unique rowKeys
                && unique grouped
                && counts
                && (rows |> List.forall (fun row -> (array "values" row).Length = columns.Length))
                && (groups.IsEmpty || Set.ofList rowKeys = Set.ofList grouped)
            then
                Ok()
            else
                fail
                    path
                    "Table columns and rows require valid joins, unique keys, matching widths and disjoint covering groups."

    let singletonRegions =
        ClaimGrind.Presentation.Screen.singletonRoles
        |> List.map (
            ClaimGrind.Domain.Vocabulary.token ClaimGrind.Presentation.RegionRole.vocabulary
        )

    let regions path =
        function
        | JsonValue.Array values ->
            let roles =
                values
                |> List.choose (JsonValue.tryMember "role")
                |> List.filter (fun role ->
                    singletonRegions |> List.exists (JsonValue.String >> (=) role))

            if unique roles then
                Ok()
            else
                fail path "Only FACTS may repeat within a screen."
        | _ -> fail path "Expected ordered regions."

    let screen path value =
        let groups =
            array "currentGroups" value |> List.choose (JsonValue.tryMember "group")

        if unique groups then
            Ok()
        else
            fail path "Current groups must be unique."
