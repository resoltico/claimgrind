namespace ClaimGrind.Tests.Architecture.NegativeFixtures

open System
open ClaimGrind.Domain
open ClaimGrind.Wire


/// A deferred body keeps its call in a compiler-generated type outside the declaring one. The
/// architecture tests select that type by the member's name.
type ClockCall =
    static member Read() = DateTimeOffset.UtcNow
    static member ClockInClosure() = fun () -> DateTimeOffset.UtcNow

    static member ClockInTask() =
        task {
            do! System.Threading.Tasks.Task.CompletedTask
            return DateTimeOffset.UtcNow
        }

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


type TimeOrderedIdentifierCall =
    static member Read() = Guid.CreateVersion7()

type LocalTimeCall =
    static member Read() = DateTimeOffset.UnixEpoch.ToLocalTime()

type TemporaryPathCall =
    static member Read() = System.IO.Path.GetTempPath()

type KeyGenerationCall =
    static member Read() =
        System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256
        )

type ConsoleCall =
    static member Read() = Console.Out

type ProcessCall =
    static member Read() =
        System.Diagnostics.Process.GetCurrentProcess()

type DelayCall =
    static member Read() = System.Threading.Tasks.Task.Delay 1

type SleepCall =
    static member Read() = System.Threading.Thread.Sleep 1

type PeriodicTimerCall =
    static member Read() =
        new System.Threading.PeriodicTimer(TimeSpan.FromSeconds 1.)

type ApplicationContextCall =
    static member Read() = AppContext.BaseDirectory

type ApplicationDomainCall =
    static member Read() = AppDomain.CurrentDomain

type OperatingSystemCall =
    static member Read() = OperatingSystem.IsLinux()

type ActivationCall =
    static member Read() = Activator.CreateInstance typeof<obj>

type AssemblyLoadingCall =
    static member Read() =
        System.Reflection.Assembly.Load "control"

type FormattedPrintCall =
    static member Read() = printfn "control"

/// Verification imports a public key into an algorithm object that generated none.
type KeyImport =
    static member Read() =
        System.Security.Cryptography.ECDsa.Create()

type JsonSerializerCall =
    static member Write() =
        System.Text.Json.JsonSerializer.Serialize("control")

    static member SerializerInClosure() =
        fun () -> System.Text.Json.JsonSerializer.Serialize("control")

    static member SerializerInTask() =
        task {
            do! System.Threading.Tasks.Task.CompletedTask
            return System.Text.Json.JsonSerializer.Serialize("control")
        }

type DatabaseDriverCall =
    static member Open(connection: Npgsql.NpgsqlConnection) = connection.Open()

    static member DriverInClosure(connection: Npgsql.NpgsqlConnection) = fun () -> connection.Open()

    static member DriverInTask(connection: Npgsql.NpgsqlConnection) =
        task {
            do! System.Threading.Tasks.Task.CompletedTask
            connection.Open()
        }

type internal DatabaseSessionCall =
    static member Read row =
        ClaimGrind.Application.Storage.DatabaseSession.value<int> 0 row

    static member SessionInClosure() =
        fun row -> ClaimGrind.Application.Storage.DatabaseSession.value<int> 0 row

    static member SessionInTask row =
        task {
            do! System.Threading.Tasks.Task.CompletedTask
            return ClaimGrind.Application.Storage.DatabaseSession.value<int> 0 row
        }

type DirectEnumeration =
    static member Read() =
        ClaimGrind.Json.Codec.enumeration [ 0, "ZERO" ]

    static member EnumerationInClosure() =
        fun () -> ClaimGrind.Json.Codec.enumeration [ 0, "ZERO" ]

    static member EnumerationInTask() =
        task {
            do! System.Threading.Tasks.Task.CompletedTask
            return ClaimGrind.Json.Codec.enumeration [ 0, "ZERO" ]
        }


type TaskModuleFromClient =
    static member Read() =
        ClaimGrind.Domain.Tasks.Case.Open.declaration
