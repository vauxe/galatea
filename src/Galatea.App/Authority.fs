namespace Galatea.App

open System.Globalization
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
        AuthorityRevision(Format.sha256Hex (Encoding.UTF8.GetBytes payload))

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

    let private providerConfigPayload (provider: ProviderConfig) =
        let number (value: int option) =
            value
            |> Option.map (fun present -> present.ToString CultureInfo.InvariantCulture)
            |> Canonical.optional

        let baseUrl, keyEnv, maxTokens, authFile =
            match provider.kind with
            | OpenAiChatGptKind
            | OpenAiChatGptLiteKind -> None, None, None, provider.authFile
            | _ -> provider.baseUrl, provider.keyEnv, provider.maxTokens, None

        Canonical.fields
            [ ProviderKind.name provider.kind
              provider.model
              Canonical.optional baseUrl
              Canonical.optional keyEnv
              number maxTokens
              Canonical.optional provider.reasoningEffort
              number provider.contextWindow
              Canonical.optional authFile ]

    let derive
        (activeProvider: string option)
        (providerConfig: ProviderConfig option)
        (binding: ModelBinding)
        (skillsDirectory: string option)
        (toolCapabilities: EffectiveToolCapability list)
        : AuthoritySet =
        let (ModelIdentity model) = binding.identity

        let providerPayload =
            Canonical.fields
                [ "provider-disclosure"
                  Canonical.optional activeProvider
                  (providerConfig |> Option.map providerConfigPayload |> Canonical.optional)
                  binding.provider
                  binding.endpoint
                  model
                  binding.credentialPrincipal ]

        let toolPayload =
            toolCapabilities
            |> List.map toolCapabilityPayload
            |> fun capabilities ->
                Canonical.fields (
                    "tool-reach"
                    :: Canonical.fields [ "skills"; Canonical.optional skillsDirectory ]
                    :: capabilities
                )

        { providerRevision = revision providerPayload
          providerPayload = providerPayload
          toolRevision = revision toolPayload
          toolPayload = toolPayload }
