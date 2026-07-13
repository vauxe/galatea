namespace Galatea.App

open System.Globalization
open System.Security.Cryptography
open System.Text
open Galatea.Core
open Galatea.Runtime

type AuthoritySet =
    { providerRevision: AuthorityRevision
      providerPayload: string
      toolRevision: AuthorityRevision
      toolPayload: string }

module Authority =

    let private revision (payload: string) =
        SHA256.HashData(Encoding.UTF8.GetBytes payload)
        |> Array.map (fun (value: byte) -> value.ToString "x2")
        |> String.concat ""
        |> AuthorityRevision

    let private toolCapabilityPayload capability =
        match capability with
        | UnconfinedRun run ->
            Canonical.fields
                [ "run"
                  "unconfined"
                  run.timeoutSec.ToString("R", CultureInfo.InvariantCulture)
                  run.shellProgram
                  Canonical.fields run.shellArgs
                  run.workingDirectory ]
        | McpCapability mcp ->
            match mcp.transport with
            | McpStdio(command, args) -> Canonical.fields [ "mcp"; mcp.prefix; "stdio"; command; Canonical.fields args ]
            | McpStreamableHttp url -> Canonical.fields [ "mcp"; mcp.prefix; "streamable-http"; url ]

    let derive
        (activeProvider: string)
        (providerConfig: ProviderConfig option)
        (binding: ModelBinding)
        (toolCapabilities: EffectiveToolCapability list)
        : AuthoritySet =
        let (ModelIdentity model) = binding.identity

        let providerPayload =
            Canonical.fields
                [ "provider-disclosure"
                  activeProvider
                  (providerConfig |> Option.map Json.serialize |> Canonical.optional)
                  binding.provider
                  binding.endpoint
                  model
                  binding.credentialPrincipal ]

        let toolPayload =
            toolCapabilities
            |> List.map toolCapabilityPayload
            |> fun capabilities -> Canonical.fields ("tool-reach" :: capabilities)

        { providerRevision = revision providerPayload
          providerPayload = providerPayload
          toolRevision = revision toolPayload
          toolPayload = toolPayload }
