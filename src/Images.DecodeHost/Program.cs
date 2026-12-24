using Images.Services;

// The reply stream carries pixels, so anything a decoder library prints goes to the error stream.
var replies = Console.OpenStandardOutput();
Console.SetOut(Console.Error);
return DecodeHostServer.Run(Console.OpenStandardInput(), replies);
