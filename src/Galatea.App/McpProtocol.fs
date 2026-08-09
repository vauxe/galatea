namespace Galatea.App

module McpProtocol =
    type Transport = McpTransport
    type Client = McpClient
    type internal SessionExpiredException = McpSessionExpiredException

    let internal protocolVersion = McpHandshake.protocolVersion
    let internal validateInitializeResult = McpHandshake.validateInitializeResult
    let stdioTransport = McpStdioTransport.stdioTransport
    let internal emptyObj = McpJsonRpcClient.emptyObj
    let connect = McpJsonRpcClient.connect
    let internal connectHttp = McpHttpClient.connectHttp
