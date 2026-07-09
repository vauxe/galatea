module Galatea.Runtime.TestSuites

open Expecto

let tests =
    testList "Galatea.Runtime.TestSuites" [ SerializationTests.tests; StoreTests.tests; LoopTests.tests ]
