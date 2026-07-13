module Galatea.Core.PropertyTests

open Expecto
open FsCheck
open Galatea.TestSupport
open Galatea.Core

let tests =
    testList
        "Galatea.Core.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig fsConfig "decide is total" (fun (state: State) (event: Event) ->
                    Decide.decide state event |> ignore
                    true)

                testPropertyWithConfig fsConfig "decide emits at most one command" (fun (state: State) (event: Event) ->
                    let _, command = Decide.decide state event
                    Option.count command <= 1)

                testPropertyWithConfig
                    fsConfig
                    "every fitted prompt respects its complete budget"
                    (fun (PositiveInt chars) (events: Event list) ->
                        let catalog =
                            { revision = CatalogRevision "empty"
                              tools = [] }

                        let genesis = { constitution = [] }
                        let standing = StandingMaterial []

                        match Assemble.assemble { chars = chars } genesis standing catalog events with
                        | Fit prompt -> Assemble.inputChars prompt <= chars
                        | Overflow _ -> true) ] ]
