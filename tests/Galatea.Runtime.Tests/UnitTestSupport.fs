module Galatea.Runtime.UnitTestSupport

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

let seq n = SemanticSeq n

let contract name =
    ToolDefinition.create (ToolName name) (name + " tool") (Some "{\"type\":\"object\"}")

let catalog = ToolCatalog.create [ contract "first"; contract "second" ]

let catalogBindings digestFor =
    catalog.tools
    |> List.map (fun definition ->
        let (ToolName name) = definition.tool
        definition.contract, Digest(digestFor name))

let authorityRevision = AuthorityRevision "authority"

let toolActivation =
    { catalogRevision = catalog.revision
      authorityRevision = authorityRevision
      bindingSetDigest = Digest "binding-set" }

let modelBinding =
    { identity = ModelIdentity "test-model"
      provider = "test"
      endpoint = "local"
      credentialPrincipal = "test-principal"
      authorityRevision = authorityRevision }

let input id text =
    { inputId = InputId id
      principal = Principal "ada"
      content = [ Text text ] }

let semanticInput input = Input(input.principal, input.content)

let accepted state event =
    Decide.decide state event
    |> Option.defaultWith (fun () -> failwithf "expected %A to be admissible in %A" event state)

let testGenesisRecord =
    { roleIdentity = "test-role"
      projectIdentity = "/test-project"
      constitutionSource = "/test-role/constitution.md"
      constitution = ""
      profileSource = None
      profile = None
      createdAt = Instant 0L }

let rawStore () =
    let dir =
        Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString "N")

    Store.init dir
    Store.registerAuthority dir authorityRevision "{}"
    Store.registerCatalogBindings dir toolActivation catalog (catalogBindings (fun name -> "implementation:" + name))
    dir

let tmpDir () =
    let dir = rawStore ()
    Store.createGenesis dir testGenesisRecord
    dir

let clock = { now = fun () -> Instant 1000L }

let noOutput =
    { deliver = fun _ _ -> Task.FromResult()
      notify = fun _ -> Task.FromResult() }

let genesis = GenesisRecord.core testGenesisRecord
let standing = StandingMaterial []

let semanticRecordsAfter dir watermark =
    let rec read cursor reversed =
        match Store.readSemanticPageAfter dir cursor 256 with
        | [] -> List.rev reversed
        | page -> read (List.last page).sequence (List.rev page @ reversed)

    read watermark []

let modelAttemptRecords dir =
    let rec read cursor reversed =
        match Store.readModelAttemptsPageAfter dir cursor 256 with
        | [] -> List.rev reversed
        | page -> read (Some((List.last page).basedOn)) (List.rev page @ reversed)

    read None []
