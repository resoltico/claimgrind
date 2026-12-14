namespace ClaimGrind.Application.Reads

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open Npgsql

module internal NoteReads =
    let findNote (tx: ReadTx) id =
        let connection = tx.Connection
        let token = tx.CancellationToken
        NoteStorage.find connection id token

    let notePage (tx: ReadTx) (query: NoteStorage.PageQuery) =
        let connection = tx.Connection
        let token = tx.CancellationToken
        NoteStorage.page connection query token
