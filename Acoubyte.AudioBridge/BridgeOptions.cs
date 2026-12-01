using System.Globalization;
using System.Net;
using Acoubyte.Audio;

namespace Acoubyte.AudioBridge;

internal sealed record BridgeOptions(int WebPort, int[] PcmPorts, IPAddress PcmBind)
{
    public static BridgeOptions Parse(string[] args)
    {
        int web = PcmWebSocket.ConsolePort;
        int[] ports = Enumerable.Range(PcmWebSocket.FirstPcmPort, 4).ToArray();
        IPAddress bind = IPAddress.Loopback;
        var seen = new HashSet<string>();
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || !seen.Add(args[i]))
                throw new ArgumentException($"缺少参数值或参数重复：{args[i]}。");
            string value = args[i + 1];
            switch (args[i])
            {
                case "--web-port":
                    web = ParsePort(value);
                    break;
                case "--pcm-ports":
                    ports = value.Split(',').Select(ParsePort).ToArray();
                    break;
                case "--pcm-bind":
                    if (!IPAddress.TryParse(value, out IPAddress? address))
                        throw new ArgumentException("--pcm-bind 需要 IPv4 或 IPv6 地址。");
                    bind = address;
                    break;
                default:
                    throw new ArgumentException($"未知参数：{args[i]}。");
            }
        }

        if (ports.Length is < 2 or > 64 || ports.Length % 2 != 0 || ports.Append(web).Distinct().Count() != ports.Length + 1)
            throw new ArgumentException("PCM 端口须为 1 至 32 对，所有端口（包括网页端口）须互不重复。");

        return new BridgeOptions(web, ports, bind);
    }

    public string EndpointUrl(int port)
    {
        IPAddress host = PcmBind.Equals(IPAddress.Any) ? IPAddress.Loopback
            : PcmBind.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : PcmBind;
        return new UriBuilder("ws", host.ToString(), port, PcmWebSocket.Path).Uri.AbsoluteUri;
    }

    private static int ParsePort(string value) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535
            ? port : throw new ArgumentException($"端口须为 1 至 65535：{value}。");
}
