namespace Galatea.Runtime

open System
open Galatea.Core

[<RequireQualifiedAccess>]
type AgentSessionFailure =
    | InvalidSeed of StateContentError
    | InvalidState of CurrentViewsError
    | InvalidIdentity of IdentityError
    | InvalidThread of string
    | ThreadLimitExceeded
    | ThreadMissing of ThreadId
    | ThreadConflict of ThreadId
    | Store of AgentStoreError
    | StatePayload of string

module AgentSession =

    let private decodeState (row: StateRow) =
        Codec.decode<AgentState> row.payload
        |> Result.mapError AgentSessionFailure.StatePayload

    let internal decode viewLimits row =
        decodeState row
        |> Result.bind (
            AgentState.validate viewLimits
            >> Result.mapError AgentSessionFailure.InvalidState
        )

    let private readState store =
        AgentStore.readState store
        |> Result.mapError AgentSessionFailure.Store
        |> Result.bind decodeState

    let private threadRow revision thread : ThreadRow =
        { id = thread |> ThreadContext.id |> ThreadId.toText
          revision = revision
          payload = Codec.encode thread }

    let private decodeThread (row: ThreadRow) =
        Codec.decode<ThreadContext> row.payload
        |> Result.mapError AgentSessionFailure.InvalidThread
        |> Result.bind (fun thread ->
            let id = ThreadContext.id thread

            if ThreadId.toText id <> row.id then
                Error(AgentSessionFailure.InvalidThread "thread row and payload differ")
            else
                ThreadContext.tryCreate id (ThreadContext.turn thread) (ThreadContext.workingDirectory thread)
                |> Result.mapError (sprintf "%A" >> AgentSessionFailure.InvalidThread))

    let readThreadVersion id store =
        AgentStore.readThread store (ThreadId.toText id)
        |> Result.mapError AgentSessionFailure.Store
        |> Result.bind (function
            | None -> Ok None
            | Some row -> decodeThread row |> Result.map (fun thread -> Some(row.revision, thread)))

    let readThread id store =
        readThreadVersion id store |> Result.map (Option.map snd)

    let threads maximumThreads store =
        if maximumThreads < 1 then
            Error AgentSessionFailure.ThreadLimitExceeded
        else
            AgentStore.readThreads store
            |> Result.mapError AgentSessionFailure.Store
            |> Result.bind (fun rows ->
                if rows.Length > maximumThreads then
                    Error AgentSessionFailure.ThreadLimitExceeded
                else
                    rows
                    |> List.fold
                        (fun decoded row ->
                            decoded
                            |> Result.bind (fun values ->
                                decodeThread row |> Result.map (fun thread -> thread :: values)))
                        (Ok [])
                    |> Result.map List.rev)

    let read maximumThreads viewLimits store =
        AgentStore.readState store
        |> Result.mapError AgentSessionFailure.Store
        |> Result.bind (decode viewLimits)
        |> Result.bind (fun state ->
            threads maximumThreads store
            |> Result.bind (fun values ->
                if values |> List.exists (ThreadContext.id >> (=) (AgentState.defaultThread state)) then
                    Ok state
                else
                    Error(AgentSessionFailure.ThreadMissing(AgentState.defaultThread state))))

    let create maximumThreads directory seed workingDirectory createdAt contentLimits =
        if maximumThreads < 1 then
            Error AgentSessionFailure.ThreadLimitExceeded
        else
            match StateContent.tryCreate contentLimits [ AgentContent.Text seed ] with
            | Error error -> Error(AgentSessionFailure.InvalidSeed error)
            | Ok seedContent ->
                let nonce = Guid.NewGuid().ToString("N")

                match AgentId.derive [ "created"; nonce ] with
                | Error error -> Error(AgentSessionFailure.InvalidIdentity error)
                | Ok agent ->
                    match ThreadId.derive [ AgentId.toText agent; "default" ] with
                    | Error error -> Error(AgentSessionFailure.InvalidIdentity error)
                    | Ok thread ->
                        let context =
                            ThreadContext.tryCreate thread 0L workingDirectory
                            |> Result.defaultWith (fun error -> invalidOp (sprintf "%A" error))

                        let views =
                            CurrentViews.tryCreate
                                { maxGoals = 0; maxMemoryItems = 0 }
                                (Profile.create seedContent)
                                []
                                []
                            |> Result.defaultWith (fun error -> invalidOp (sprintf "%A" error))

                        let state = AgentState.create agent thread views
                        let (Instant timestamp) = createdAt

                        AgentStore.createWithThreads directory (Codec.encode state) [ threadRow 0L context ] timestamp
                        |> Result.mapError AgentSessionFailure.Store
                        |> Result.map (fun store ->
                            AgentViews.rebuildState store state |> ignore
                            store)

    let openExisting maximumThreads viewLimits directory =
        AgentStore.openExisting directory
        |> Result.mapError AgentSessionFailure.Store
        |> Result.bind (fun store ->
            match read maximumThreads viewLimits store with
            | Ok _ -> Ok store
            | Error error ->
                (store :> IDisposable).Dispose()
                Error error)

    let createThread maximumThreads workingDirectory store =
        readState store
        |> Result.bind (fun state ->
            ThreadId.derive
                [ AgentId.toText (AgentState.agent state)
                  "thread"
                  Guid.NewGuid().ToString("N") ]
            |> Result.mapError AgentSessionFailure.InvalidIdentity
            |> Result.bind (fun id ->
                let thread =
                    ThreadContext.tryCreate id 0L workingDirectory
                    |> Result.defaultWith (fun error -> invalidOp (sprintf "%A" error))

                AgentStore.admitThread store maximumThreads (threadRow 0L thread)
                |> Result.mapError AgentSessionFailure.Store
                |> Result.bind (function
                    | ThreadAdmission.Created _ -> Ok thread
                    | ThreadAdmission.LimitExceeded -> Error AgentSessionFailure.ThreadLimitExceeded
                    | ThreadAdmission.Existing _ -> Error(AgentSessionFailure.ThreadConflict id))))

    let ensureThread maximumThreads id workingDirectory store =
        let requested =
            ThreadContext.tryCreate id 0L workingDirectory
            |> Result.defaultWith (fun error -> invalidOp (sprintf "%A" error))

        AgentStore.admitThread store maximumThreads (threadRow 0L requested)
        |> Result.mapError AgentSessionFailure.Store
        |> Result.bind (function
            | ThreadAdmission.Created _ -> Ok(requested, true)
            | ThreadAdmission.LimitExceeded -> Error AgentSessionFailure.ThreadLimitExceeded
            | ThreadAdmission.Existing row ->
                decodeThread row
                |> Result.bind (fun existing ->
                    if ThreadContext.workingDirectory existing = workingDirectory then
                        Ok(existing, false)
                    else
                        Error(AgentSessionFailure.ThreadConflict id)))

    let setWorkingDirectory thread workingDirectory store =
        readThreadVersion thread store
        |> Result.bind (function
            | None -> Error(AgentSessionFailure.ThreadMissing thread)
            | Some(revision, current) ->
                let next = ThreadContext.withWorkingDirectory workingDirectory current

                AgentStore.updateThread store (ThreadId.toText thread) revision (Codec.encode next)
                |> Result.mapError AgentSessionFailure.Store
                |> Result.map (fun () -> next))
