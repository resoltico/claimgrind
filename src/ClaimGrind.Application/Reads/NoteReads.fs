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
    let notePage (tx: ReadTx) (query: NoteStorage.PageQuery) =
        let connection = tx.Connection
        let token = tx.CancellationToken
        NoteStorage.page connection query token
