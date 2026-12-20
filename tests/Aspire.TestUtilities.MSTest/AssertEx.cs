// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;

namespace Aspire.TestUtilities;

/// <summary>
/// Assertions used by the repository's tests that have no direct MSTest equivalent.
/// </summary>
public static partial class AssertEx
{
    /// <summary>
    /// Verifies that every item in the collection passes the inspector, reporting every failure.
    /// </summary>
    public static void All<T>(IEnumerable<T> collection, Action<T> inspector)
        => All(collection, (item, _) => inspector(item));

    /// <summary>
    /// Verifies that every item in the collection passes the inspector, reporting every failure.
    /// </summary>
    public static void All<T>(IEnumerable<T> collection, Action<T, int> inspector)
    {
        ArgumentNullException.ThrowIfNull(collection);

        var failures = new List<string>();
        var index = 0;
        foreach (var item in collection)
        {
            try
            {
                inspector(item, index);
            }
            catch (Exception ex)
            {
                failures.Add($"[{index}] {item}: {ex.Message}");
            }

            index++;
        }

        if (failures.Count > 0)
        {
            Assert.Fail($"{failures.Count} of {index} item(s) failed:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
        }
    }

    /// <summary>
    /// Verifies that every item in the collection passes the asynchronous inspector, reporting every failure.
    /// </summary>
    public static async Task AllAsync<T>(IEnumerable<T> collection, Func<T, Task> inspector)
    {
        ArgumentNullException.ThrowIfNull(collection);

        var failures = new List<string>();
        var index = 0;
        foreach (var item in collection)
        {
            try
            {
                await inspector(item);
            }
            catch (Exception ex)
            {
                failures.Add($"[{index}] {item}: {ex.Message}");
            }

            index++;
        }

        if (failures.Count > 0)
        {
            Assert.Fail($"{failures.Count} of {index} item(s) failed:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
        }
    }

    /// <summary>
    /// Verifies that the collection has exactly one item per inspector and that each item passes the inspector at the same position.
    /// </summary>
    public static void Collection<T>(IEnumerable<T> collection, params Action<T>[] inspectors)
    {
        ArgumentNullException.ThrowIfNull(collection);

        var items = collection.ToArray();
        if (items.Length != inspectors.Length)
        {
            Assert.Fail($"Expected {inspectors.Length} item(s) but found {items.Length}: [{string.Join(", ", items)}].");
        }

        for (var i = 0; i < items.Length; i++)
        {
            try
            {
                inspectors[i](items[i]);
            }
            catch (Exception ex)
            {
                throw new AssertFailedException($"Item at index {i} ({items[i]}) failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Verifies that the collection has exactly one item per inspector and that each item passes the asynchronous inspector at the same position.
    /// </summary>
    public static async Task CollectionAsync<T>(IEnumerable<T> collection, params Func<T, Task>[] inspectors)
    {
        ArgumentNullException.ThrowIfNull(collection);

        var items = collection.ToArray();
        if (items.Length != inspectors.Length)
        {
            Assert.Fail($"Expected {inspectors.Length} item(s) but found {items.Length}: [{string.Join(", ", items)}].");
        }

        for (var i = 0; i < items.Length; i++)
        {
            try
            {
                await inspectors[i](items[i]);
            }
            catch (Exception ex)
            {
                throw new AssertFailedException($"Item at index {i} ({items[i]}) failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Verifies that the dictionary contains the key and returns its value.
    /// </summary>
    public static TValue ContainsKey<TKey, TValue>(TKey expected, IEnumerable<KeyValuePair<TKey, TValue>> dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);

        foreach (var pair in dictionary)
        {
            if (EqualityComparer<TKey>.Default.Equals(pair.Key, expected))
            {
                return pair.Value;
            }
        }

        Assert.Fail($"Expected key '{expected}' was not found. Keys: [{string.Join(", ", dictionary.Select(p => p.Key))}].");
        return default!;
    }

    /// <summary>
    /// Verifies that two strings are equal, optionally ignoring case, line ending and whitespace differences
    /// with the same semantics as the corresponding xUnit options.
    /// </summary>
    /// <param name="ignoreWhiteSpaceDifferences">Treats any non-empty run of whitespace (including non-breaking spaces) as equal to any other.</param>
    /// <param name="ignoreAllWhiteSpace">Ignores all whitespace.</param>
    public static void AreEqual(string? expected, string? actual, bool ignoreCase = false, bool ignoreLineEndingDifferences = false, bool ignoreWhiteSpaceDifferences = false, bool ignoreAllWhiteSpace = false)
    {
        Assert.AreEqual(Normalize(expected), Normalize(actual), ignoreCase);

        string? Normalize(string? value)
        {
            if (value is null)
            {
                return null;
            }

            if (ignoreLineEndingDifferences)
            {
                value = value.Replace("\r\n", "\n").Replace('\r', '\n');
            }

            if (ignoreAllWhiteSpace)
            {
                return WhiteSpaceRegex().Replace(value, string.Empty);
            }

            return ignoreWhiteSpaceDifferences ? WhiteSpaceRegex().Replace(value, " ") : value;
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpaceRegex();

    /// <summary>
    /// Runs the action and returns the exception it throws, or <see langword="null"/> when it completes.
    /// </summary>
    public static Exception? RecordException(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Runs the function and returns the exception it throws, or <see langword="null"/> when it completes.
    /// </summary>
    public static Exception? RecordException(Func<object?> func)
    {
        try
        {
            func();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Awaits the task returned by the function and returns the exception it throws, or <see langword="null"/> when it completes.
    /// </summary>
    public static async Task<Exception?> RecordExceptionAsync(Func<Task> func)
    {
        try
        {
            await func();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
