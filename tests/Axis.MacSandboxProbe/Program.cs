using System.Net.Sockets;

if (args.Length != 2 || !int.TryParse(args[1], out var port)) return 2;
var fileAccess = "denied";
try
{
    _ = File.ReadAllText(args[0]);
    fileAccess = "allowed";
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

var networkAccess = "denied";
try
{
    using var client = new TcpClient();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    await client.ConnectAsync("127.0.0.1", port, timeout.Token);
    networkAccess = "allowed";
}
catch (Exception exception) when (exception is SocketException or OperationCanceledException or UnauthorizedAccessException) { }

Console.WriteLine($"file={fileAccess};network={networkAccess}");
return 0;
