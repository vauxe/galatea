namespace Galatea.App

module Mcp =
    type Transport = McpProtocol.Transport
    type Client = McpProtocol.Client
    type internal SessionExpiredException = McpProtocol.SessionExpiredException
    type MountTransport = McpMountTransport
    type MountOptions = McpMountOptions

    let stdioTransport = McpProtocol.stdioTransport
    let connect = McpProtocol.connect
    let internal mountClient = McpAdapter.mountClient
    let mount = McpAdapter.mount
