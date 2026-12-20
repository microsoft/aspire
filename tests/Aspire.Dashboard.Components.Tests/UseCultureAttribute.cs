// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Reflection;

namespace Aspire.Dashboard.Components.Tests;

/// <summary>
/// Apply this attribute to a test class or method to replace <see cref="CultureInfo.CurrentCulture" />
/// and <see cref="CultureInfo.CurrentUICulture" /> with another culture while the test runs.
/// </summary>
/// <remarks>
/// MSTest has no before/after test attribute hook, so <see cref="Shared.DashboardTestContext" /> applies
/// this attribute from its <c>[TestInitialize]</c> method. A method-level attribute wins over a class-level one.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class UseCultureAttribute : Attribute
{
    private readonly Lazy<CultureInfo> _culture;
    private readonly Lazy<CultureInfo> _uiCulture;

    /// <summary>
    /// Replaces the culture and UI culture with <paramref name="culture" />.
    /// </summary>
    /// <param name="culture">The name of the culture.</param>
    public UseCultureAttribute(string culture)
        : this(culture, culture) { }

    /// <summary>
    /// Replaces the culture and UI culture with <paramref name="culture" /> and <paramref name="uiCulture" />.
    /// </summary>
    /// <param name="culture">The name of the culture.</param>
    /// <param name="uiCulture">The name of the UI culture.</param>
    public UseCultureAttribute(string culture, string uiCulture)
    {
        _culture = new Lazy<CultureInfo>(() => new CultureInfo(culture, false));
        _uiCulture = new Lazy<CultureInfo>(() => new CultureInfo(uiCulture, false));
    }

    /// <summary>
    /// Gets the culture.
    /// </summary>
    public CultureInfo Culture => _culture.Value;

    /// <summary>
    /// Gets the UI culture.
    /// </summary>
    public CultureInfo UICulture => _uiCulture.Value;

    /// <summary>
    /// Applies the attribute declared on <paramref name="testMethod" /> or, failing that, on
    /// <paramref name="testClass" />. Disposing the result restores the previous cultures.
    /// </summary>
    internal static IDisposable? Apply(Type testClass, MethodInfo? testMethod)
    {
        var attribute = testMethod?.GetCustomAttribute<UseCultureAttribute>(inherit: true)
            ?? testClass.GetCustomAttribute<UseCultureAttribute>(inherit: true);
        return attribute is null ? null : new CultureScope(attribute.Culture, attribute.UICulture);
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _originalCulture = CultureInfo.CurrentCulture;
        private readonly CultureInfo _originalUICulture = CultureInfo.CurrentUICulture;

        public CultureScope(CultureInfo culture, CultureInfo uiCulture)
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
            CultureInfo.CurrentCulture.ClearCachedData();
            CultureInfo.CurrentUICulture.ClearCachedData();
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _originalCulture;
            CultureInfo.CurrentUICulture = _originalUICulture;
            CultureInfo.CurrentCulture.ClearCachedData();
            CultureInfo.CurrentUICulture.ClearCachedData();
        }
    }
}