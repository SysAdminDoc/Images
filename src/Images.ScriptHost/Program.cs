using System.Text;
using Images.Scripting;

// The reply stream carries one JSON line per request, so anything a script prints goes to the
// error stream, which the viewer reads with a size cap.
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var replies = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false };
Console.SetOut(Console.Error);
using var requests = new StreamReader(Console.OpenStandardInput(), utf8);
return ScriptHostServer.Run(requests, replies);
