// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using System.Text;

[assembly: Aspire.Hosting.Tests.DiagnosticTestTrace]

namespace Aspire.Hosting.Tests;

/// <summary>Records each test start and end so the running test is known if the machine is lost.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class DiagnosticTestTraceAttribute : BeforeAfterTestAttribute
{
    private static readonly object s_lock = new();
    private static readonly FileStream? s_stream = Open();

    public override void Before(MethodInfo methodUnderTest, IXunitTest test) => Write("START", test);

    public override void After(MethodInfo methodUnderTest, IXunitTest test) => Write("END", test);

    private static FileStream? Open()
    {
        var path = Environment.GetEnvironmentVariable("DIAG_TEST_TRACE");

        // WriteThrough plus shared reads lets a separate process upload the file while tests run.
        // Child test hosts inherit the variable, so each process needs its own file.
        return string.IsNullOrEmpty(path)
            ? null
            : new FileStream($"{path}.{Environment.ProcessId}.log", FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.WriteThrough);
    }

    private static void Write(string kind, IXunitTest test)
    {
        if (s_stream is null)
        {
            return;
        }

        lock (s_lock)
        {
            s_stream.Write(Encoding.UTF8.GetBytes($"{DateTime.UtcNow:HH:mm:ss.fff} {kind} {test.TestDisplayName.ReplaceLineEndings(" ")}\n"));
            s_stream.Flush();
        }
    }
}
