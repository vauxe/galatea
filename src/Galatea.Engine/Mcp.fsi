namespace Galatea.Engine

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type McpToolInfo =
    {
        serverName: string
        toolName: string
        qualifiedName: string
        description: string
        inputSchema: string
        readOnly: bool
    }

[<Sealed; NoEquality; NoComparison>]
type McpManager =
    new: config: AppConfig * ?filesDir: string * ?home: string -> McpManager
    /// Discover configured servers once. Direct calls start only the named server.
    member Discover: ct: CancellationToken -> Task<Result<McpToolInfo list, string>>
    /// Search the session snapshot without starting servers.
    member SearchTools: query: string * maxResults: int -> McpToolInfo list

    member CallTool:
        qualifiedName: string * arguments: System.Text.Json.JsonElement * ct: CancellationToken * ?filesDir: string ->
            Task<Result<ToolOutput, string>>

    member DisposeAsync: unit -> ValueTask
    interface IAsyncDisposable
