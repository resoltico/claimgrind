module ClaimGrind.Tests.AdviceWireFixtures

open System.Text.Json.Nodes
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// Complete unrelated availability members so focused raw vectors isolate their intended defect.
let completeAdviceWire (raw: string) =
    let value = JsonNode.Parse raw |> nonNull

    let offered =
        (value["acts"] |> nonNull).AsArray()
        |> Seq.map (fun item -> (item |> nonNull).GetValue<string>())
        |> Set.ofSeq

    let maintenance = value["maintenance"] |> nonNull
    let paused = maintenance["pauseId"] <> null
    let blocked = JsonArray()

    for token in CaseAdvice.taskIds |> List.map TaskId.token do
        if not (Set.contains token offered) then
            let item = JsonObject()
            item["act"] <- JsonValue.Create token
            let reason = JsonObject()

            reason["code"] <-
                JsonValue.Create(
                    if paused then
                        "REGISTER_MAINTENANCE"
                    else
                        "RESOURCE_UNAVAILABLE"
                )

            reason["action"] <-
                JsonValue.Create(if paused then "READ_CURRENT" else "ASK_FOR_ACCESS")

            item["reason"] <- reason
            blocked.Add item

    value["blocked"] <- blocked
    value.ToJsonString()
