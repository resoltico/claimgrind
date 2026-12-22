namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open ClaimGrind.Domain
open ClaimGrind.Json

open System
open System.Globalization
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Npgsql

/// Administration commit confirmation was lost; inspect current state before another command.
type internal AdministrationOutcomeUnknownException() =
    inherit
        Exception(
            "Administration commit confirmation was lost; inspect current state before another command."
        )

/// Raised only where persisted rows fail their format contract.
type internal RecordCorruptException(reason: string) =
    inherit Exception(reason)

/// A ledger entry whose signature does not verify under the installation's pinned key.
type internal LedgerSignatureException() =
    inherit RecordCorruptException("A ledger entry signature does not verify.")

/// A ledger entry that records a login other than the one its authority appends through.
type internal LedgerAttributionException() =
    inherit RecordCorruptException("A ledger entry records an unexpected appending login.")

/// Rows share an immutable column lookup for their result set and own their captured values.
type internal NamedRow private (ordinals: Dictionary<string, int>, values: obj array) =
    member _.TryValue name =
        match ordinals.TryGetValue name with
        | true, index -> Some values[index]
        | _ -> None

    static member Reader(reader: System.Data.Common.DbDataReader) =
        let ordinals = Dictionary<string, int>(reader.FieldCount, StringComparer.Ordinal)

        // Map.ofArray previously retained the last value for a duplicated column name.
        for index in 0 .. reader.FieldCount - 1 do
            ordinals[reader.GetName index] <- index

        fun () -> NamedRow(ordinals, Array.init reader.FieldCount reader.GetValue)

module internal DatabaseSession =
    let admitted create raw =
        create raw
        |> Option.defaultWith (fun () ->
            raise (RecordCorruptException "Invalid stored identifier or position."))

    let statement (connection: NpgsqlConnection) sql (parameters: objnull array) =
        let statement = new NpgsqlCommand(sql, connection)

        for value in parameters do
            statement.Parameters.Add(NpgsqlParameter(Value = value)) |> ignore

        statement

    let execute connection sql parameters (token: CancellationToken) =
        task {
            use statement = statement connection sql parameters
            return! statement.ExecuteNonQueryAsync(token)
        }

    let row (reader: NpgsqlDataReader) =
        Array.init reader.FieldCount reader.GetValue

    /// Initialize once for each result set, then capture independent rows as the reader advances.
    let namedRow (reader: System.Data.Common.DbDataReader) = NamedRow.Reader reader

    /// Hash an ordered, canonical JSON text row stream without retaining the result set.
    let witness connection sql parameters (token: CancellationToken) =
        task {
            use hash =
                System.Security.Cryptography.IncrementalHash.CreateHash(
                    System.Security.Cryptography.HashAlgorithmName.SHA256
                )

            use command = statement connection sql parameters
            use! reader = command.ExecuteReaderAsync(token)
            let mutable reading = true

            while reading do
                let! available = reader.ReadAsync(token)
                reading <- available

                if available then
                    hash.AppendData(System.Text.Encoding.UTF8.GetBytes(reader.GetString(0) + "\n"))

            return hash.GetHashAndReset() |> Convert.ToHexStringLower
        }

    let private readRows
        prepare
        makeReader
        (connection: NpgsqlConnection)
        sql
        parameters
        (token: CancellationToken)
        =
        task {
            use command = statement connection sql parameters
            // These callers opt in only for fixed SQL. Plans are reused by Npgsql's physical pool;
            // every execution still binds current values and runs in the current transaction.
            if prepare then
                do! command.PrepareAsync(token)

            use! reader = command.ExecuteReaderAsync(token)
            let read = makeReader reader
            let rows = ResizeArray<_>()
            let mutable reading = true

            while reading do
                let! found = reader.ReadAsync(token)
                if found then rows.Add(read ()) else reading <- false

            return List.ofSeq rows
        }

    let private positionalReader reader = fun () -> row reader

    let rows connection sql parameters token =
        readRows false positionalReader connection sql parameters token

    let namedRows connection sql parameters token =
        readRows false namedRow connection sql parameters token

    let preparedRows connection sql parameters token =
        readRows true positionalReader connection sql parameters token

    let preparedNamedRows connection sql parameters token =
        readRows true namedRow connection sql parameters token

    let namedValue<'T> name (row: NamedRow) =
        match row.TryValue name with
        | Some(:? 'T as value) -> value
        | _ -> raise (RecordCorruptException "Invalid stored column type or name.")

    let namedOptional<'T> name (row: NamedRow) =
        match row.TryValue name with
        | Some value when Convert.IsDBNull value -> None
        | Some(:? 'T as value) -> Some value
        | _ -> raise (RecordCorruptException "Invalid stored column type or name.")

    let value<'T> index (row: obj array) =
        match row[index] with
        | :? 'T as value -> value
        | _ -> raise (RecordCorruptException "Invalid stored column type.")

    let optional<'T> index (row: obj array) =
        if Convert.IsDBNull row[index] then
            None
        else
            Some(value<'T> index row)

    let nullValue = box DBNull.Value

    let parameter value =
        value |> Option.map box |> Option.defaultValue nullValue

    let instant index row =
        DateTimeOffset(value<DateTime> index row)

    // Explicit era and UTC formatting avoids server DateStyle and Npgsql infinity conversions.
    let dateExpression column =
        $"CASE WHEN {column} IS NULL THEN NULL WHEN NOT isfinite({column}) THEN 'invalid' ELSE to_char({column}, 'YYYY-MM-DD AD') END"

    let instantExpression column =
        $"CASE WHEN NOT isfinite({column}) THEN 'invalid' ELSE to_char({column} AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\" AD') END"

    let private parsedCalendarDate (text: string) =

        match
            DateOnly.TryParseExact(
                text,
                (CalendarDate.ExactFormat + " 'AD'"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.None
            )
        with
        | true, parsed when
            parsed.ToString((CalendarDate.ExactFormat + " 'AD'"), CultureInfo.InvariantCulture) =
                text
            ->
            parsed
        | _ -> raise (RecordCorruptException "Invalid stored calendar date.")

    let calendarDate index row =
        parsedCalendarDate (value<string> index row)

    let optionalCalendarDate index row =
        optional<string> index row |> Option.map parsedCalendarDate

    let namedOptionalCalendarDate name row =
        namedOptional<string> name row |> Option.map parsedCalendarDate


    let private recordedText text =
        let format = JsonFormats.InstantFormat + " 'AD'"

        match
            DateTimeOffset.TryParseExact(
                text,
                format,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
            )
        with
        | true, parsed when parsed.ToString(format, CultureInfo.InvariantCulture) = text -> parsed
        | _ -> raise (RecordCorruptException "Invalid stored ledger instant.")

    let recordedInstant index row = recordedText (value<string> index row)

    let namedRecordedInstant name row =
        recordedText (namedValue<string> name row)

    let private transactionWithOptions (source: NpgsqlDataSource) isolation options token action =
        task {
            use _diagnostic = FailureDiagnostics.scope FailurePhase.Open

            let! connection =
                task {
                    try
                        return!
                            FailureDiagnostics.measured FailurePhase.Open (fun () ->
                                source.OpenConnectionAsync(token).AsTask())
                    with error ->
                        FailureDiagnostics.report error
                        return raise error
                }

            let mutable transaction: NpgsqlTransaction option = None

            let! outcome =
                task {
                    try
                        let! started = connection.BeginTransactionAsync(isolation, options, token)
                        transaction <- Some started

                        let! result =
                            FailureDiagnostics.measured FailurePhase.Read (fun () ->
                                action connection started)

                        return Ok result
                    with error ->
                        FailureDiagnostics.report error

                        return
                            Error(
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture error
                            )
                }

            do!
                FailureDiagnostics.measured FailurePhase.Cleanup (fun () ->
                    task {
                        match transaction with
                        | Some transaction ->
                            do! FailureDiagnostics.cleanup transaction.DisposeAsync
                        | None -> ()

                        do! FailureDiagnostics.cleanup connection.DisposeAsync
                    })

            match outcome with
            | Ok result -> return result
            | Error error ->
                error.Throw()
                return Unchecked.defaultof<_>
        }

    let transaction source isolation token action =
        transactionWithOptions source isolation NpgsqlTransactionOptions.None token action

    let read source token action =
        transactionWithOptions
            source
            Data.IsolationLevel.RepeatableRead
            NpgsqlTransactionOptions.ReadOnly
            token
            (fun connection _ ->
                FailureDiagnostics.phase FailurePhase.Read
                action connection)

    let private sent = ref 0

    /// Whether this process has sent, or may yet send, a COMMIT. A process that runs one command
    /// and finds none after cancellation knows that the command committed nothing.
    let commitSent () = Volatile.Read(&sent.contents) > 0

    /// Sends a commit unless cancellation was requested. It counts as sent from before that last
    /// check, so a reader that sees no commit after cancellation knows none can follow.
    let committing (token: CancellationToken) (commit: unit -> Task) =
        task {
            Interlocked.Increment(&sent.contents) |> ignore

            if token.IsCancellationRequested then
                Interlocked.Decrement(&sent.contents) |> ignore
                token.ThrowIfCancellationRequested()

            do! commit ()
        }

    let commitUncertain (error: PostgresException) =
        error.InvariantSeverity = "FATAL"
        || error.InvariantSeverity = "PANIC"
        || error.SqlState.StartsWith("08", StringComparison.Ordinal)
        || error.SqlState = "40003"

    let commit (transaction: NpgsqlTransaction) (token: CancellationToken) =
        committing token (fun () ->
            task {
                FailureDiagnostics.phase FailurePhase.Commit

                try
                    do! transaction.CommitAsync(token)
                with
                | :? PostgresException as error when commitUncertain error ->
                    FailureDiagnostics.reportAt FailurePhase.Commit error
                    return raise (AdministrationOutcomeUnknownException())
                | :? PostgresException as error -> return raise error
                | (:? NpgsqlException | :? OperationCanceledException | :? TimeoutException | :? IO.IOException) as error ->
                    FailureDiagnostics.reportAt FailurePhase.Commit error
                    return raise (AdministrationOutcomeUnknownException())
            })
