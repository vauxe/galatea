namespace Galatea.App

open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module BlobStore =

    let private fail operation failure =
        raise (InvalidDataException(sprintf "blob %s failed: %A" operation failure))

    let private blobReference reference =
        { hash = reference |> ExactContentRef.digest |> ContentDigest.toText
          mediaType = ExactContentRef.mediaType reference
          byteLength = ExactContentRef.byteLength reference }

    let create maximumBytes (agent: Agent) : ContentStore =
        let store = Agent.store agent

        let find hash =
            task {
                match ContentDigest.tryParse hash with
                | Error _ -> return None
                | Ok digest ->
                    match Content.find maximumBytes store digest with
                    | Ok None -> return None
                    | Ok(Some(reference, bytes)) -> return Some(blobReference reference, bytes)
                    | Error failure -> return fail "find" failure
            }

        { put =
            fun mediaType bytes ->
                task {
                    match Content.publish maximumBytes store mediaType bytes with
                    | Ok reference -> return blobReference reference
                    | Error failure -> return fail "put" failure
                }
          find = find
          get =
            fun requested ->
                task {
                    match! find requested.hash with
                    | None -> return None
                    | Some(actual, bytes) when actual = requested -> return Some bytes
                    | Some _ -> return fail "get" "the requested reference does not match stored content"
                } }
