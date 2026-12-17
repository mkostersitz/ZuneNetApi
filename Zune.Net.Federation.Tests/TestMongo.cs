using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Zune.Net.Federation.Tests;

/// <summary>
/// A throwaway mongod for the tests, using the binary the EphemeralMongo7 runtime package
/// copies into the output folder. Started directly because EphemeralMongo's own runner is
/// built against MongoDB.Driver 2.x, while this repo uses 3.x.
/// </summary>
public sealed class TestMongo : IDisposable
{
    readonly Process _process;
    readonly string _dataDirectory;

    public string ConnectionString { get; }

    public TestMongo()
    {
        string rid = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win-x64"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx-arm64" : "linux-x64";
        string exe = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "mongod.exe" : "mongod";
        string mongod = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", "mongodb", "bin", exe);

        _dataDirectory = Directory.CreateTempSubdirectory("zune-federation-tests-").FullName;
        int port = FreePort();
        _process = Process.Start(new ProcessStartInfo(mongod,
            $"--dbpath \"{_dataDirectory}\" --port {port} --bind_ip 127.0.0.1 --quiet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        ConnectionString = $"mongodb://127.0.0.1:{port}/?directConnection=true";
        var admin = new MongoClient(ConnectionString).GetDatabase("admin");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                admin.RunCommand<BsonDocument>(new BsonDocument("ping", 1));
                break;
            }
            catch (Exception) when (DateTime.UtcNow < deadline && !_process.HasExited)
            {
                Thread.Sleep(200);
            }
        }
    }

    static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(10_000);
            }
        }
        finally
        {
            _process.Dispose();
            try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
        }
    }
}
