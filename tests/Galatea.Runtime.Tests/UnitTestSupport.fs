module Galatea.Runtime.UnitTestSupport

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

let seq n = SemanticSeq n
let revision value = Revision value

let contract name =
    ToolDefinition.create (ToolName name) (name + " tool") (Some "{\"type\":\"object\"}")

let catalog = ToolCatalog.create [ contract "first"; contract "second" ]

let catalogBindings digestFor =
    catalog.tools
    |> List.map (fun definition ->
        let (ToolName name) = definition.tool
        definition.contract, Digest(digestFor name))

let authorityRevision = revision "authority"

let modelBinding =
    { identity = ModelIdentity "test-model"
      provider = "test"
      endpoint = "local"
      credentialPrincipal = "test-principal"
      authorityRevision = authorityRevision }

let input id text =
    Input(InputId id, Principal "ada", [ Text text ])

let turn basedOn =
    { basedOn = seq basedOn
      frameDigest = Digest "frame"
      model = modelBinding.identity
      catalogRevision = catalog.revision }

let tmpDir () =
    let dir =
        Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString "N")

    Store.init dir
    Store.registerAuthority dir authorityRevision "{}"
    Store.registerCatalogBindings dir catalog (catalogBindings (fun name -> "implementation:" + name))
    dir

let clock = { now = fun () -> Instant 1000L }

let noUi =
    { deliver = fun _ _ -> Task.FromResult()
      stream = ignore
      notify = fun _ -> Task.FromResult() }

let genesis = { constitution = []; pinned = [] }
