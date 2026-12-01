using Acoubyte.AudioBridge;

try
{
    if (args.Contains("--help") || args.Contains("-h"))
    {
        Console.WriteLine("""
            Acoubyte Audio Bridge
            dotnet run --project Acoubyte.AudioBridge -- [options]

              --web-port PORT              Local control panel (default: 8760)
              --pcm-ports A1,B1,A2,B2,...  PCM ports in A/B pairs (default: 8761,8762,8763,8764)
              --pcm-bind IP                PCM binding address (default: 127.0.0.1)
              --help                       Show options
            """);
        return 0;
    }

    var options = BridgeOptions.Parse(args);
    await using var app = BridgeHost.Create(options);
    await app.StartAsync();
    Console.WriteLine($"音线桥控制台  http://127.0.0.1:{options.WebPort}/");
    Console.WriteLine($"PCM 监听地址  {options.PcmBind}");
    for (int i = 0; i < options.PcmPorts.Length; i += 2)
        Console.WriteLine($"线路 {i / 2 + 1}  {options.EndpointUrl(options.PcmPorts[i])}  ↔  {options.EndpointUrl(options.PcmPorts[i + 1])}");
    await app.WaitForShutdownAsync();
    return 0;
}
catch (Exception exception) when (exception is ArgumentException or IOException)
{
    Console.Error.WriteLine($"音线桥启动失败。{exception.Message}");
    return 1;
}
