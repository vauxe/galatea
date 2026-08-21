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

    let createForStore maximumBytes (store: AgentStore) : BlobReader =
        let find hash =
            task {
                match ContentDigest.tryParse hash with
                | Error _ -> return None
                | Ok digest ->
                    match AgentStore.readContentObject store hash with
                    | Error failure -> return fail "find" failure
                    | Ok None -> return None
                    | Ok(Some row) ->
                        match ExactContentRef.tryCreate digest row.mediaType row.byteLength None with
                        | Error failure -> return fail "find" failure
                        | Ok reference ->
                            match AgentContentStore.read maximumBytes store reference with
                            | Ok bytes -> return Some(blobReference reference, bytes)
                            | Error failure -> return fail "find" failure
            }

        fun requested ->
            task {
                match! find requested.hash with
                | None -> return None
                | Some(actual, bytes) when actual = requested -> return Some bytes
                | Some _ -> return fail "get" "the requested reference does not match stored content"
            }
