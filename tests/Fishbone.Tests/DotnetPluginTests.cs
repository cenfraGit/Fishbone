using Fishbone.Plugins.Dotnet;

namespace Fishbone.Tests;

public class DotnetPluginTests
{
    private static FishboneConfiguration Config() => new FishboneConfiguration().AddPlugin(new DotnetPlugin());

    [Fact]
    public void RuntimeTypes_AreReachedByTheirFullName()
    {
        var env = FishboneProgram.Run("""
            let path = System.IO.Path.Combine("a", "b.txt");
            let sb = System.Text.StringBuilder();
            sb.Append("x");
            sb.Append(42);
            let text = sb.ToString();
            let hex = System.Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("hi"));
            """, Config());

        Assert.Equal(Path.Combine("a", "b.txt"), env.GetValue("path"));
        Assert.Equal("x42", env.GetValue("text"));
        Assert.Equal("6869", env.GetValue("hex"));
    }

    [Fact]
    public void ATcpRoundTrip_OnLoopback_Works()
    {
        var env = FishboneProgram.Run("""
            let listener = System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            let client = System.Net.Sockets.TcpClient("127.0.0.1", listener.LocalEndpoint.Port);
            let server = listener.AcceptTcpClient();
            let writer = System.IO.StreamWriter(client.GetStream());
            writer.WriteLine("ping");
            writer.Flush();
            let line = System.IO.StreamReader(server.GetStream()).ReadLine();
            client.Close();
            server.Close();
            listener.Stop();
            """, Config());

        Assert.Equal("ping", env.GetValue("line"));
    }

    [Fact]
    public void OnlyNamesAScriptCanWrite_AreRegistered()
    {
        var names = Config().BuiltIns.Keys;

        Assert.Contains("System.Net.Sockets.TcpClient", names);
        Assert.DoesNotContain(names, name => name.Contains('`') || name.Contains('+'));
        // the host's own assemblies stay out, only the runtime's types go in
        Assert.DoesNotContain(names, name => name.StartsWith("Fishbone.") || name.StartsWith("Xunit."));
    }

    [Fact]
    public void AllTheNames_FitInOneNamespaceTree()
    {
        // a type whose full name is also a namespace would clash here, on this runtime
        var config = Config();
        FishboneProgram.Run("let x = 1;", config);
        Assert.Contains(config.Describe().Symbols, symbol => symbol.Name == "System");
    }
}
