// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;

string[] inputs = args.Length == 0 ? ["443", "invalid", "70000", "8080"] : args;

foreach (var input in inputs)
{
    guard (int.TryParse(input, out var port) && port is >= 1 and <= 65535) else
    {
        Console.WriteLine($"Skipping invalid port: {input}");
        continue;
    }

    Console.WriteLine($"Valid port: {port}");
}
Console.WriteLine();

PrintEndpoint("https://example.com:8443");
PrintEndpoint("not a URI");

static void PrintEndpoint(string input)
{
    guard (TryParseUri(input, out var uri, out var error)) else
    {
        Console.WriteLine(error.Message);
        return;
    }

    Console.WriteLine($"Endpoint: {uri.Host}:{uri.Port}");
}

static bool TryParseUri(
    string input,
    [NotNullWhen(true)] out Uri? uri,
    [NotNullWhen(false)] out Exception? error)
{
    if (Uri.TryCreate(input, UriKind.Absolute, out uri))
    {
        error = null;
        return true;
    }

    error = new UriFormatException($"'{input}' is not an absolute URI.");
    return false;
}
