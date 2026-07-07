module Galatea.Runtime.TestSuites

open Expecto

let tests =
    testList
        "Galatea.Runtime.TestSuites"
        [ Galatea.Runtime.SerializationTests.tests
          Galatea.Runtime.StoreTests.tests
          Galatea.Runtime.LoopTests.tests ]
