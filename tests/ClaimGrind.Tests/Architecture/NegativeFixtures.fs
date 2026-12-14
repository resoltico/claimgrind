namespace ClaimGrind.Tests.Architecture.NegativeFixtures

open System
open ClaimGrind.Domain
open ClaimGrind.Wire


type ClockCall =
    static member Read() = DateTimeOffset.UtcNow


type JsonSerializerCall =
    static member Write() =
        System.Text.Json.JsonSerializer.Serialize("control")



type DirectEnumeration =
    static member Read() =
        ClaimGrind.Json.Codec.enumeration [ 0, "ZERO" ]


type TaskModuleFromClient =
    static member Read() =
        ClaimGrind.Domain.Tasks.Case.Open.declaration
