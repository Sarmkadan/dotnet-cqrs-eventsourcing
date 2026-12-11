#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Globalization;
using DotNetCqrsEventSourcing.Infrastructure.Formatters;
using FluentAssertions;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests.Infrastructure;

/// <summary>
/// Contains unit tests for <see cref="CsvFormatter"/> covering field quoting, delimiters,
/// column attributes, culture-independent value formatting, null handling, and
/// spreadsheet formula injection neutralisation.
/// </summary>
public class CsvFormatterTests
{
    private static readonly string NewLine = Environment.NewLine;

    private readonly CsvFormatter _formatter = new();

    /// <summary>
    /// Formats a single string value as a one-column, header-less CSV row and returns the field text.
    /// </summary>
    private string FormatSingleValue(string? value, CsvFormatOptions? options = null) =>
        _formatter.FormatWithoutHeaders(new[] { new TextRow { Value = value } }, options);

    /// <summary>
    /// Verifies that values containing the delimiter, double quotes, or line breaks are quoted,
    /// and that embedded double quotes are doubled.
    /// </summary>
    [Theory]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData("x\ry", "\"x\ry\"")]
    [InlineData("plain", "plain")]
    public void Format_QuotesFieldsContainingSpecialCharacters(string value, string expectedField)
    {
        FormatSingleValue(value).Should().Be(expectedField + NewLine);
    }

    /// <summary>
    /// Verifies that with a semicolon delimiter only values containing ';' are quoted,
    /// while values containing ',' are written unquoted.
    /// </summary>
    [Fact]
    public void Format_WithSemicolonDelimiter_QuotesOnlyValuesContainingSemicolon()
    {
        var rows = new[] { new TwoColumnRow { First = "a;b", Second = "a,b" } };

        var csv = _formatter.Format(rows, CsvFormatOptions.WithSemicolonDelimiter());

        csv.Should().Be("First;Second" + NewLine + "\"a;b\";a,b" + NewLine);
    }

    /// <summary>
    /// Verifies that properties marked with <see cref="CsvIgnoreAttribute"/> are excluded
    /// from both the header row and the data rows.
    /// </summary>
    [Fact]
    public void Format_ExcludesPropertiesMarkedWithCsvIgnore()
    {
        var rows = new[] { new IgnoreRow { Id = 1, Secret = "hidden", Name = "alice" } };

        var csv = _formatter.Format(rows);

        csv.Should().Be("Id,Name" + NewLine + "1,alice" + NewLine);
    }

    /// <summary>
    /// Verifies that <see cref="CsvColumnAttribute.Name"/> renames the header, that
    /// <see cref="CsvColumnAttribute.Order"/> sorts annotated columns first, and that
    /// unannotated properties follow in declaration order.
    /// </summary>
    [Fact]
    public void Format_AppliesCsvColumnNameAndOrder_KeepingUnannotatedPropertiesInDeclarationOrder()
    {
        var rows = new[] { new OrderedRow { Plain1 = 1, Z = 2, A = 3, Plain2 = 4 } };

        var csv = _formatter.Format(rows);

        csv.Should().Be("Alpha,Zeta,Plain1,Plain2" + NewLine + "3,2,1,4" + NewLine);
    }

    /// <summary>
    /// Verifies that dates use <see cref="CsvFormatOptions.DateFormat"/> and that dates and
    /// decimals ignore a German current culture, using '.' as the decimal separator and
    /// invariant month names.
    /// </summary>
    [Fact]
    public void Format_UsesInvariantCulture_ForDatesAndDecimals_UnderGermanCurrentCulture()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var rows = new[]
            {
                new MeasurementRow { Timestamp = new DateTime(2026, 12, 11, 9, 5, 0), Amount = 1234.5m, Ratio = 0.25d }
            };
            var options = new CsvFormatOptions { DateFormat = "MMMM dd yyyy HH:mm" };

            var csv = _formatter.FormatWithoutHeaders(rows, options);

            csv.Should().Be("December 11 2026 09:05,1234.5,0.25" + NewLine);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    /// <summary>
    /// Verifies that null values are written as empty fields, including a row where every value is null.
    /// </summary>
    [Fact]
    public void Format_WritesNullValuesAsEmptyFields()
    {
        var rows = new[]
        {
            new NullableRow { Name = null, Count = null },
            new NullableRow { Name = "x", Count = 5 }
        };

        var csv = _formatter.Format(rows);

        csv.Should().Be("Name,Count" + NewLine + "," + NewLine + "x,5" + NewLine);
    }

    /// <summary>
    /// Verifies that <see cref="CsvFormatter.FormatWithoutHeaders{T}"/> copies its options
    /// and leaves the caller's <see cref="CsvFormatOptions"/> instance unchanged.
    /// </summary>
    [Fact]
    public void FormatWithoutHeaders_DoesNotMutateCallerOptions()
    {
        var rows = new[] { new TwoColumnRow { First = "a", Second = "b" } };
        var options = new CsvFormatOptions { Delimiter = ';', IncludeHeaders = true, NeutralizeFormulaInjection = false };

        var csv = _formatter.FormatWithoutHeaders(rows, options);

        options.IncludeHeaders.Should().BeTrue();
        options.Delimiter.Should().Be(';');
        options.NeutralizeFormulaInjection.Should().BeFalse();
        csv.Should().Be("a;b" + NewLine);
    }

    /// <summary>
    /// Verifies that an empty collection produces <see cref="string.Empty"/> rather than a header-only row.
    /// </summary>
    [Fact]
    public void Format_ReturnsEmptyString_ForEmptyCollection()
    {
        _formatter.Format(Enumerable.Empty<TwoColumnRow>()).Should().BeEmpty();
        _formatter.FormatWithoutHeaders(Enumerable.Empty<TwoColumnRow>()).Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that string values starting with '=', '+', '-' or '@' are prefixed with a single
    /// quote by default, and that the prefixed field is quoted if it also needs quoting.
    /// </summary>
    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+1", "'+1")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("=a,b", "\"'=a,b\"")]
    public void Format_NeutralizesFormulaTriggers_ByDefault(string value, string expectedField)
    {
        FormatSingleValue(value).Should().Be(expectedField + NewLine);
    }

    /// <summary>
    /// Verifies that with <see cref="CsvFormatOptions.NeutralizeFormulaInjection"/> disabled,
    /// formula-like string values are written exactly as provided.
    /// </summary>
    [Theory]
    [InlineData("=1+1", "=1+1")]
    [InlineData("@SUM(A1)", "@SUM(A1)")]
    [InlineData("=a,b", "\"=a,b\"")]
    public void Format_LeavesFormulaTriggers_WhenNeutralizationDisabled(string value, string expectedField)
    {
        var options = new CsvFormatOptions { NeutralizeFormulaInjection = false };

        FormatSingleValue(value, options).Should().Be(expectedField + NewLine);
    }

    /// <summary>
    /// Verifies that <see cref="CsvFormatter.FormatWithoutHeaders{T}"/> keeps a disabled
    /// <see cref="CsvFormatOptions.NeutralizeFormulaInjection"/> setting from the caller's options.
    /// </summary>
    [Fact]
    public void FormatWithoutHeaders_HonoursDisabledFormulaNeutralization()
    {
        var rows = new[] { new TextRow { Value = "=1+1" } };
        var options = new CsvFormatOptions { NeutralizeFormulaInjection = false };

        _formatter.FormatWithoutHeaders(rows, options).Should().Be("=1+1" + NewLine);
    }

    /// <summary>
    /// Verifies that formula neutralisation applies only to string values: numeric values
    /// that begin with '-' and strings that do not begin with a trigger character are left unchanged.
    /// </summary>
    [Fact]
    public void FormatWithoutHeaders_NeutralizesOnlyStringValues()
    {
        var rows = new[] { new MixedRow { Number = -5, Text = "hello" } };

        _formatter.FormatWithoutHeaders(rows).Should().Be("-5,hello" + NewLine);
    }

    /// <summary>
    /// Row with a single nullable string column, used for single-value formatting tests.
    /// </summary>
    public sealed class TextRow
    {
        public string? Value { get; set; }
    }

    /// <summary>
    /// Row with two plain string columns, used for delimiter and option tests.
    /// </summary>
    public sealed class TwoColumnRow
    {
        public string First { get; set; } = string.Empty;

        public string Second { get; set; } = string.Empty;
    }

    /// <summary>
    /// Row with a property excluded through <see cref="CsvIgnoreAttribute"/>.
    /// </summary>
    public sealed class IgnoreRow
    {
        public int Id { get; set; }

        [CsvIgnore]
        public string Secret { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;
    }

    /// <summary>
    /// Row whose columns are renamed and reordered through <see cref="CsvColumnAttribute"/>.
    /// </summary>
    public sealed class OrderedRow
    {
        public int Plain1 { get; set; }

        [CsvColumn("Zeta", Order = 1)]
        public int Z { get; set; }

        [CsvColumn("Alpha", Order = 0)]
        public int A { get; set; }

        public int Plain2 { get; set; }
    }

    /// <summary>
    /// Row with date, decimal, and floating-point columns used for culture-independence tests.
    /// </summary>
    public sealed class MeasurementRow
    {
        public DateTime Timestamp { get; set; }

        public decimal Amount { get; set; }

        public double Ratio { get; set; }
    }

    /// <summary>
    /// Row with nullable columns used for null-handling tests.
    /// </summary>
    public sealed class NullableRow
    {
        public string? Name { get; set; }

        public int? Count { get; set; }
    }

    /// <summary>
    /// Row mixing a numeric and a string column, used to confirm formula neutralisation skips non-strings.
    /// </summary>
    public sealed class MixedRow
    {
        public int Number { get; set; }

        public string Text { get; set; } = string.Empty;
    }
}
