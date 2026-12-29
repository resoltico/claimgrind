namespace ClaimGrind.Tests.Architecture.NegativeFixtures

open System
open ClaimGrind.Domain
open ClaimGrind.Wire


type ClockCall =
    static member Read() = DateTimeOffset.UtcNow

type EnvironmentCall =
    static member Read() = Environment.MachineName

type FilesystemCall =
    static member Read() = System.IO.File.Exists "control"

type RandomnessCall =
    static member Read() =
        System.Security.Cryptography.RandomNumberGenerator.GetBytes 1

type HttpCall =
    static member Read() = new System.Net.Http.HttpClient()

type SocketCall =
    static member Read() = new System.Net.Sockets.TcpClient()

type NameResolutionCall =
    static member Read() = System.Net.Dns.GetHostName()

type TimeZoneCall =
    static member Read() = TimeZoneInfo.Local

type CurrentCultureCall =
    static member Read() =
        System.Globalization.CultureInfo.CurrentCulture

type EmbeddedResourceCall =
    static member Read() =
        typeof<ClockCall>.Assembly.GetManifestResourceNames()


type JsonSerializerCall =
    static member Write() =
        System.Text.Json.JsonSerializer.Serialize("control")



type DirectEnumeration =
    static member Read() =
        ClaimGrind.Json.Codec.enumeration [ 0, "ZERO" ]


type TaskModuleFromClient =
    static member Read() =
        ClaimGrind.Domain.Tasks.Case.Open.declaration
