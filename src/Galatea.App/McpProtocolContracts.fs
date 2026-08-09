namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks

type McpTransport =
    { send: string -> Task<unit>
      receive: unit -> Task<string option>
      dispose: unit -> unit }

type McpClient =
    { call: string -> obj -> Task<JsonElement>
      notify: string -> obj -> Task<unit>
      dispose: unit -> unit }

type internal McpSessionExpiredException(message: string) =
    inherit Exception(message)
