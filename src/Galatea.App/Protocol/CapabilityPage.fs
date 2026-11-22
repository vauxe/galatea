namespace Galatea.Protocol

type CapabilityEntry =
    { name: string
      description: string
      source: string
      selected: bool }

type CapabilityPage =
    { session_id: string
      entries: CapabilityEntry list
      cursor: string option }
