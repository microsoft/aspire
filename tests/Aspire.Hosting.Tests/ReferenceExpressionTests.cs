// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Hosting.Tests;
[Trait("Partition", "5")]
public class ReferenceExpressionTests
{
    [Theory]
    [InlineData("world", "Hello world", "Hello world")]
    [InlineData("{", "Hello {{", "Hello {")]
    [InlineData("}", "Hello }}", "Hello }")]
    [InlineData("{1}", "Hello {{1}}", "Hello {1}")]
    [InlineData("{x}", "Hello {{x}}", "Hello {x}")]
    [InlineData("{{x}}", "Hello {{x}}", "Hello {x}")]
    public void TestReferenceExpressionCreateInputStringTreatedAsLiteral(string input, string expectedFormat, string expectedExpression)
    {
        var refExpression = ReferenceExpression.Create($"Hello {input}");
        Assert.Equal(expectedFormat, refExpression.Format);

        // Generally, the input string should end up unchanged in the expression, since it's a literal
        var expr = refExpression.ValueExpression;
        Assert.Equal(expectedExpression, expr);
    }

    [Theory]
    [InlineData("{x}", "{x}")]
    [InlineData("{x", "{x")]
    [InlineData("x}", "x}")]
    [InlineData("{1 var}", "{1 var}")]
    [InlineData("{var 1}", "{var 1}")]
    [InlineData("{1myVar}", "{1myVar}")]
    [InlineData("{myVar1}", "{myVar1}")]
    public void ReferenceExpressionHandlesValueWithNonParameterBrackets(string input, string expected)
    {
        var expr = ReferenceExpression.Create($"{input}").ValueExpression;
        Assert.Equal(expected, expr);
    }

    [Theory]
    [InlineData("{0}", new string[] { "abc123" }, "abc123")]
    [InlineData("{0} test", new string[] { "abc123" }, "abc123 test")]
    [InlineData("test {0}", new string[] { "abc123" }, "test abc123")]
    [InlineData("https://{0}:{1}/{2}?key={3}", new string[] { "test.com", "443", "path", "1234" }, "https://test.com:443/path?key=1234")]
    public void ReferenceExpressionHandlesValueWithParameterBrackets(string input, string[] parameters, string expected)
    {
        var expr = ReferenceExpression.Create($"{input}", [new HostUrl("test")], parameters, []).ValueExpression;
        Assert.Equal(expected, expr);
    }

    public static readonly object[][] ValidFormattingInParameterBracketCases = [
        ["{0:D}", new DateTime(2024,05,22)],
        ["{0:N}", 123456.78]
    ];

    [Theory, MemberData(nameof(ValidFormattingInParameterBracketCases))]
    public void ReferenceExpressionHandlesValueWithFormattingInParameterBrackets(string input, string parameterValue)
    {
        var expected = string.Format(CultureInfo.InvariantCulture, input, parameterValue);

        var expr = ReferenceExpression.Create($"{input}", [new HostUrl("test")], [parameterValue], []).ValueExpression;
        Assert.Equal(expected, expr);
    }

    [Fact]
    public void ReferenceExpressionHandlesValueWithoutBrackets()
    {
        var s = "Test";
        var expr = ReferenceExpression.Create($"{s}").ValueExpression;
        Assert.Equal("Test", expr);
    }

    [Fact]
    public async Task ReferenceExpressionWithBracketsAndInterpolation()
    {
        var v = new Value();

        var expr = ReferenceExpression.Create($"[{{\"api_uri\":\"{v}\"}}]");

        Assert.Equal("[{\"api_uri\":\"{value}\"}]", expr.ValueExpression);
        Assert.Equal("[{\"api_uri\":\"Hello World\"}]", await expr.GetValueAsync(default));
    }

    [Fact]
    public async Task ReferenceExpressionWithEscapedBracketsAndInterpolation()
    {
        var v = new Value();

        var expr = ReferenceExpression.Create($"[{{{{\"api_uri\":\"{v}\"}}}}]");

        Assert.Equal("[{\"api_uri\":\"{value}\"}]", expr.ValueExpression);
        Assert.Equal("[{\"api_uri\":\"Hello World\"}]", await expr.GetValueAsync(default));
    }

    [Fact]
    public async Task ReferenceExpressionIsUrlEncoded()
    {
        var v = new Value();

        var expr = ReferenceExpression.Create($"Text: {v:uri}");

        Assert.Equal("Text: Hello%20World", await expr.GetValueAsync(default));
    }

    [Fact]
    public async Task ReferenceExpressionBuilderSupportsNullFormat()
    {
        var b = new ReferenceExpressionBuilder();
        b.Append($"Text: ");
        b.AppendFormatted("foo", format: null);

        Assert.Equal("Text: foo", await b.Build().GetValueAsync(default));
    }

    // Same cases as TestReferenceExpressionCreateInputStringTreatedAsLiteral: the builder must treat
    // appended strings as literals, like ReferenceExpression.Create does.
    public static TheoryData<string, string, string> BuilderStringTreatedAsLiteralCases => new()
    {
        { "world", "Hello world", "Hello world" },
        { "{", "Hello {{", "Hello {" },
        { "}", "Hello }}", "Hello }" },
        { "{1}", "Hello {{1}}", "Hello {1}" },
        { "{x}", "Hello {{x}}", "Hello {x}" },
        { "{{x}}", "Hello {{x}}", "Hello {x}" },
    };

    [Theory]
    [MemberData(nameof(BuilderStringTreatedAsLiteralCases))]
    public void ReferenceExpressionBuilderAppendLiteralTreatsInputAsLiteral(string input, string expectedFormat, string expectedExpression)
    {
        var builder = new ReferenceExpressionBuilder();
        builder.AppendLiteral("Hello ");
        builder.AppendLiteral(input);

        var refExpression = builder.Build();
        Assert.Equal(expectedFormat, refExpression.Format);
        Assert.Equal(expectedExpression, refExpression.ValueExpression);
    }

    [Theory]
    [MemberData(nameof(BuilderStringTreatedAsLiteralCases))]
    public void ReferenceExpressionBuilderAppendFormattedStringTreatsInputAsLiteral(string input, string expectedFormat, string expectedExpression)
    {
        var builder = new ReferenceExpressionBuilder();
        builder.AppendLiteral("Hello ");
        builder.AppendFormatted(input);

        var refExpression = builder.Build();
        Assert.Equal(expectedFormat, refExpression.Format);
        Assert.Equal(expectedExpression, refExpression.ValueExpression);
    }

    [Theory]
    [MemberData(nameof(BuilderStringTreatedAsLiteralCases))]
    public void ReferenceExpressionBuilderAppendFormattedStringWithNullFormatTreatsInputAsLiteral(string input, string expectedFormat, string expectedExpression)
    {
        var builder = new ReferenceExpressionBuilder();
        builder.AppendLiteral("Hello ");
        builder.AppendFormatted(input, format: null);

        var refExpression = builder.Build();
        Assert.Equal(expectedFormat, refExpression.Format);
        Assert.Equal(expectedExpression, refExpression.ValueExpression);
    }

    [Fact]
    public async Task ReferenceExpressionBuilderAppendKeepsJsonBraces()
    {
        var v = new Value();

        var builder = new ReferenceExpressionBuilder();
        builder.Append($$"""{"myjson":"myvalue","api_uri":"{{v}}"}""");
        var expr = builder.Build();

        Assert.Equal("""{"myjson":"myvalue","api_uri":"{value}"}""", expr.ValueExpression);
        Assert.Equal("""{"myjson":"myvalue","api_uri":"Hello World"}""", await expr.GetValueAsync(default));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task IndependentValueFailuresReportLowestIndexRegardlessOfOrder(bool useExpressionResolver, bool higherIndexFailsFirst)
    {
        var first = new GatedValue("first");
        var second = new GatedValue("second");
        var expression = ReferenceExpression.Create($"{first}-{second}");
        var context = new ValueProviderContext();

        Task read = useExpressionResolver
            ? ExpressionResolver.ResolveAsync(expression, context, CancellationToken.None).AsTask()
            : expression.GetValueAsync(context, CancellationToken.None).AsTask();

        // The earlier failure cancels the remaining read. The later provider ignores that cancellation and
        // fails on its own, so its failure is an independent fault that arrives after cancellation.
        var (earlier, later) = higherIndexFailsFirst ? (second, first) : (first, second);
        earlier.Fail();
        await later.Canceled.DefaultTimeout();
        later.Fail();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => read).DefaultTimeout();
        Assert.Equal("first failed", ex.Message);
    }

    [Fact]
    public async Task ThrowingCancellationCallbackDoesNotHideTheFailureOrAbandonPendingReads()
    {
        var first = new GatedValue("first");
        var callbackFailure = new InvalidOperationException("Cancellation callback failed.");
        var second = new GatedValue("second") { CancellationFailure = callbackFailure };
        var expression = ReferenceExpression.Create($"{first}-{second}");

        var read = expression.GetValueAsync(CancellationToken.None).AsTask();
        first.Fail();
        await second.Canceled.DefaultTimeout();
        var completedBeforeSecondRead = read.IsCompleted;
        second.Complete("completed");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => read).DefaultTimeout();
        Assert.False(completedBeforeSecondRead);
        Assert.Equal("first failed", exception.Message);
    }

    [Fact]
    public async Task CallerCancellationBeforeReadsDoesNotReturnAnExpressionWithSkippedValues()
    {
        var value = new Value();
        var expression = ReferenceExpression.Create($"{value}-{value}");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => expression.GetValueAsync(cts.Token).AsTask());

        Assert.Equal(cts.Token, exception.CancellationToken);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ConnectionStringResolutionRejectsCycles(bool useExpressionResolver, bool selfReference)
    {
        var first = new RecursiveConnectionStringResource("first");
        GatedValue? condition = null;
        if (!selfReference)
        {
            condition = new GatedValue("condition");
            first.Target = new RecursiveConnectionStringResource("second") { Target = first, Condition = condition };
        }

        var expression = ReferenceExpression.Create($"{new ConnectionStringReference(first, optional: false)}");
        var context = new ValueProviderContext();

        Task read = useExpressionResolver
            ? ExpressionResolver.ResolveAsync(expression, context, CancellationToken.None).AsTask()
            : expression.GetValueAsync(context, CancellationToken.None).AsTask();

        if (condition is not null)
        {
            Assert.False(read.IsCompleted);
            condition.Complete("recursive");
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => read).DefaultTimeout();
        Assert.Equal("A cycle was encountered while resolving a value from 'first'.", exception.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentReadsOfTheSameConnectionStringAreNotACycle(bool useExpressionResolver)
    {
        var value = new GatedValue("pending");
        var resource = new ConnectionStringResource("shared", ReferenceExpression.Create($"{value}"));
        var reference = new ConnectionStringReference(resource, optional: false);
        var expression = ReferenceExpression.Create($"{reference};{reference}");
        var context = new ValueProviderContext();

        var read = useExpressionResolver ? ResolveWithContextAsync() : expression.GetValueAsync(context, CancellationToken.None).AsTask();
        Assert.False(read.IsCompleted);
        value.Complete("resolved");

        Assert.Equal("resolved;resolved", await read.DefaultTimeout());

        async Task<string?> ResolveWithContextAsync() =>
            (await ExpressionResolver.ResolveAsync(expression, context, CancellationToken.None)).Value;
    }

    private sealed class Value : IValueProvider, IManifestExpressionProvider
    {
        public string ValueExpression => "{value}";

        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default)
        {
            return new("Hello World");
        }
    }

    private sealed class TestCondition(string value) : IValueProvider, IManifestExpressionProvider, IValueWithReferences
    {
        public string ValueExpression => "{test-condition.value}";

        public IEnumerable<object> References => [this];

        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default) => new(value);
    }

    [Fact]
    public void ConditionalExpression_ValueProviders_ReturnsUnionOfBothBranches()
    {
        var param1 = new Value();
        var param2 = new Value();
        var param3 = new Value();
        var condition = new TestCondition("True");

        var whenTrue = ReferenceExpression.Create($"prefix-{param1}-{param2}");
        var whenFalse = ReferenceExpression.Create($"fallback-{param3}");

        var conditional = ReferenceExpression.CreateConditional(condition, "True", whenTrue, whenFalse);

        Assert.True(conditional.IsConditional);
        Assert.Equal(3, conditional.ValueProviders.Count);
        Assert.Same(param1, conditional.ValueProviders[0]);
        Assert.Same(param2, conditional.ValueProviders[1]);
        Assert.Same(param3, conditional.ValueProviders[2]);
    }

    [Fact]
    public void ConditionalExpression_ValueProviders_EmptyWhenBranchesHaveNoProviders()
    {
        var condition = new TestCondition("True");

        var whenTrue = ReferenceExpression.Create($"literal-a");
        var whenFalse = ReferenceExpression.Create($"literal-b");

        var conditional = ReferenceExpression.CreateConditional(condition, "True", whenTrue, whenFalse);

        Assert.True(conditional.IsConditional);
        Assert.Empty(conditional.ValueProviders);
    }

    [Fact]
    public void ConditionalExpression_References_IncludesConditionAndBothBranches()
    {
        var param1 = new Value();
        var param2 = new Value();
        var condition = new TestCondition("True");

        var whenTrue = ReferenceExpression.Create($"{param1}");
        var whenFalse = ReferenceExpression.Create($"{param2}");

        var conditional = ReferenceExpression.CreateConditional(condition, "True", whenTrue, whenFalse);

        var references = ((IValueWithReferences)conditional).References.ToList();

        // References should include the condition's references, then each branch's references
        Assert.Contains(condition, references);
        Assert.Contains(param1, references);
        Assert.Contains(param2, references);
    }

    [Fact]
    public void NestedConditionalExpression_ValueProviders_IncludesAllNestedProviders()
    {
        var outerCondition = new TestCondition("True");
        var innerCondition = new TestCondition("Yes");
        var param1 = new Value();
        var param2 = new Value();
        var param3 = new Value();

        // Inner conditional: if innerCondition == "Yes" then param1 else param2
        var innerConditional = ReferenceExpression.CreateConditional(
            innerCondition, "Yes",
            ReferenceExpression.Create($"{param1}"),
            ReferenceExpression.Create($"{param2}"));

        // Outer conditional: if outerCondition == "True" then innerConditional else param3
        var outerConditional = ReferenceExpression.CreateConditional(
            outerCondition, "True",
            innerConditional,
            ReferenceExpression.Create($"{param3}"));

        // Outer ValueProviders should be the union of:
        //   innerConditional.ValueProviders (param1, param2) + whenFalse.ValueProviders (param3)
        Assert.Equal(3, outerConditional.ValueProviders.Count);
        Assert.Same(param1, outerConditional.ValueProviders[0]);
        Assert.Same(param2, outerConditional.ValueProviders[1]);
        Assert.Same(param3, outerConditional.ValueProviders[2]);
    }

    [Fact]
    public void NestedConditionalExpression_References_IncludesAllNestedReferences()
    {
        var outerCondition = new TestCondition("True");
        var innerCondition = new TestCondition("Yes");
        var param1 = new Value();
        var param2 = new Value();
        var param3 = new Value();

        var innerConditional = ReferenceExpression.CreateConditional(
            innerCondition, "Yes",
            ReferenceExpression.Create($"{param1}"),
            ReferenceExpression.Create($"{param2}"));

        var outerConditional = ReferenceExpression.CreateConditional(
            outerCondition, "True",
            innerConditional,
            ReferenceExpression.Create($"{param3}"));

        var references = ((IValueWithReferences)outerConditional).References.ToList();

        // Outer condition's references
        Assert.Contains(outerCondition, references);
        // Inner conditional's references (condition + both branches)
        Assert.Contains(innerCondition, references);
        Assert.Contains(param1, references);
        Assert.Contains(param2, references);
        // Outer false branch
        Assert.Contains(param3, references);
    }

    [Fact]
    public void DuplicateConditionalExpressions_HaveSameName()
    {
        var condition = new TestCondition("True");
        var param1 = new Value();
        var param2 = new Value();

        var conditional1 = ReferenceExpression.CreateConditional(
            condition, "True",
            ReferenceExpression.Create($"{param1}"),
            ReferenceExpression.Create($"{param2}"));

        var conditional2 = ReferenceExpression.CreateConditional(
            condition, "True",
            ReferenceExpression.Create($"{param1}"),
            ReferenceExpression.Create($"{param2}"));

        // Two identical conditionals should produce the same hash-based name
        Assert.Equal(conditional1.ValueExpression, conditional2.ValueExpression);
    }

    private sealed class RecursiveConnectionStringResource(string name) : Resource(name), IResourceWithConnectionString
    {
        public IResourceWithConnectionString? Target { get; set; }
        public GatedValue? Condition { get; init; }

        public ReferenceExpression ConnectionStringExpression
        {
            get
            {
                var recursive = ReferenceExpression.Create($"{new ConnectionStringReference(Target ?? this, optional: false)}");
                return Condition is { } condition
                    ? ReferenceExpression.CreateConditional(condition, "recursive", recursive, ReferenceExpression.Create($"fallback"))
                    : recursive;
            }
        }
    }

    private sealed class GatedValue(string name) : IValueProvider, IManifestExpressionProvider
    {
        private readonly TaskCompletionSource<string?> _value = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ValueExpression => $"{{{name}}}";

        public Task Canceled => _canceled.Task;

        public Exception? CancellationFailure { get; init; }

        public void Complete(string value) => _value.SetResult(value);

        public void Fail() => _value.SetException(new InvalidOperationException($"{name} failed"));

        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default)
        {
            // The returned value deliberately ignores the token, like a provider running a callback that
            // doesn't observe cancellation.
            cancellationToken.Register(() =>
            {
                _canceled.TrySetResult();
                if (CancellationFailure is { } failure)
                {
                    throw failure;
                }
            });
            return new(_value.Task);
        }
    }
}
