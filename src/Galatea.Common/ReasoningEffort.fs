namespace Galatea.App.Common

open System

[<RequireQualifiedAccess>]
type internal EffortTier =
    | None
    | Minimal
    | Low
    | Medium
    | High
    | ExtraHigh
    | Maximum
    | Ultra

module internal ReasoningEffort =
    type Metadata =
        {
            tier: EffortTier
            key: string
            shortLabel: string option
            description: string
            advertisedBy: Set<ProviderKind>
        }

    let private discovery = set [ ProviderKind.Anthropic; ProviderKind.OpenAi ]

    let private entry tier key shortLabel description advertisedBy =
        {
            tier = tier
            key = key
            shortLabel = shortLabel
            description = description
            advertisedBy = advertisedBy
        }

    let private levels =
        [
            entry EffortTier.None "none" None "Request no reasoning where the model supports it." Set.empty
            entry EffortTier.Minimal "minimal" (Some "min") "Request the smallest supported reasoning effort." Set.empty
            entry EffortTier.Low "low" None "Favor faster replies with a small reasoning budget." discovery
            entry EffortTier.Medium "medium" (Some "med") "Request a moderate reasoning budget." discovery
            entry EffortTier.High "high" None "Spend more reasoning on difficult tasks." discovery
            entry EffortTier.ExtraHigh "xhigh" (Some "xh") "Request extra-high reasoning effort." discovery
            entry EffortTier.Maximum "max" None "Request the maximum reasoning effort." discovery
            entry
                EffortTier.Ultra
                "ultra"
                (Some "ult")
                "Request ultra reasoning effort on supported models."
                (Set.singleton ProviderKind.OpenAi)
        ]

    let tryFind (key: string) =
        let key = key.Trim()

        levels
        |> List.tryFind (fun level -> level.key.Equals(key, StringComparison.OrdinalIgnoreCase))

    let description key =
        tryFind key
        |> Option.map _.description
        |> Option.defaultValue "Use this reasoning tier offered by the provider."

    let advertisedBy kind =
        levels
        |> List.choose (fun level ->
            if level.advertisedBy.Contains kind then
                Some level.key
            else
                None)
