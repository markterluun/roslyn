// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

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
