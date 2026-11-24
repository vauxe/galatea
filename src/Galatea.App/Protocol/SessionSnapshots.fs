namespace Galatea.Protocol

open System
open System.Text.Json.Serialization
open Galatea.App.Common

[<RequireQualifiedAccess>]
type HostMode =
    | Standalone
    | Shared

type HostSnapshot = { instance: string; mode: HostMode }

type BindingSnapshot =
    { provider: string option
      model: string
      reasoning_effort: string option
      workdir: string
      tools: string list
      permission_mode: SessionPermissionMode }

type ContextSnapshot =
    { estimated_tokens: int64 option
      window_tokens: int64 }

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type QuestionKind =
    | Prompt
    | Approval

    member this.key =
        match this with
        | QuestionKind.Prompt -> "prompt"
        | QuestionKind.Approval -> "approval"

    interface IWireValue<QuestionKind> with
        member this.key = this.key

        static member parse value =
            match value with
            | "prompt" -> Ok QuestionKind.Prompt
            | "approval" -> Ok QuestionKind.Approval
            | _ -> Error "is not a known QuestionKind."

type QuestionSnapshot =
    { id: string
      kind: QuestionKind
      text: string
      options: string list }

module internal QuestionSnapshot =
    let denyAnswer = "Deny"
    let approveAnswer = "Approve once"
    let alwaysAnswer = "Always allow"

    let isApproval (question: QuestionSnapshot) = question.kind = QuestionKind.Approval

/// One Session as the host reports it: its settings, derived state, spend, and the message at its head.
/// Budgets belong to the root Session; a child charges its root.
type SessionSnapshot =
    {
        instance: string
        session: string
        selector: string
        title: string option
        preview: string
        parent: string option
        root: string
        profile: string option
        workspace_write: bool option
        /// The newest message on the active path; a rewind moves it to an earlier message.
        head: string option
        state: SessionRunState
        stepping: bool
        question: QuestionSnapshot option
        binding: BindingSnapshot
        budget_limit: int64 option
        tokens_charged: int64
        context: ContextSnapshot
    }

module SessionSnapshot =
    let matchesQuery (query: string) (snapshot: SessionSnapshot) =
        [ defaultArg snapshot.title ""
          snapshot.preview
          snapshot.session
          snapshot.selector
          snapshot.binding.workdir ]
        |> List.exists (fun value -> value.Contains(query, StringComparison.OrdinalIgnoreCase))

/// The accepted list ordering remains stable while later Session snapshots update its display.
type SessionListEntry =
    { snapshot: SessionSnapshot
      activity: string
      priority: int64
      last_activity: int64 }

type SessionPage =
    { entries: SessionListEntry list
      cursor: string option }
