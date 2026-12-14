namespace ClaimGrind.Application.Reads

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open Npgsql

module internal LedgerReads =
    let timelinePageUsing (tx: ReadTx) activityParts (query: TimelineStorage.PageQuery) =
        let connection = tx.Connection
        let cipher = tx.Cipher
        let token = tx.CancellationToken
        TimelineStorage.page connection cipher activityParts query token

    let timelinePage tx query = timelinePageUsing tx None query

    let previousEntries (tx: ReadTx) entries =
        let connection = tx.Connection
        let cipher = tx.Cipher
        let token = tx.CancellationToken
        TimelineStorage.previous connection cipher entries token

    let findOperation (tx: ReadTx) id =
        let connection = tx.Connection
        let cipher = tx.Cipher
        let token = tx.CancellationToken
        StoredEntries.operation connection cipher id token
