using System.Runtime.CompilerServices;

namespace Lcmp.Core;

/// <summary>
/// Abstraction over user interaction so the apps can be driven by a real
/// console (production) or by a fake (tests).
/// </summary>
public interface IUserIo
{
    /// <summary>Emit an informational/log line to the user.</summary>
    void Info(string message);

    /// <summary>Ask a yes/no question; returns true for "yes".</summary>
    Task<bool> ConfirmAsync(string question, CancellationToken ct);

    /// <summary>Yield user input lines until cancelled or end-of-input.</summary>
    IAsyncEnumerable<string> ReadLinesAsync(CancellationToken ct);
}

/// <summary>The real terminal implementation of <see cref="IUserIo"/>.</summary>
public sealed class ConsoleUserIo : IUserIo
{
    private static string Ts() => DateTime.Now.ToString("HH:mm:ss");

    public void Info(string message) => Console.WriteLine($"[{Ts()}] {message}");

    public async Task<bool> ConfirmAsync(string question, CancellationToken ct)
    {
        Console.Write(question + " ");
        string? answer = await Task.Run(Console.ReadLine, ct).ConfigureAwait(false);
        return answer is not null &&
               answer.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<string> ReadLinesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? line = await Task.Run(Console.ReadLine, ct).ConfigureAwait(false);
            if (line is null) yield break; // end of input
            yield return line.TrimStart('﻿'); // drop a stray BOM if the stream carries one
        }
    }
}
