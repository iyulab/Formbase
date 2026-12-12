using Formbase.Core.Schema;
using Xunit;

namespace Formbase.Core.Tests.Schema;

/// <summary>
/// A double or float stands for its shortest round-trip text. A cast to decimal keeps 15 significant digits on
/// .NET 10 and every binary digit on .NET 11, so a filter comparing 0.1 with a stored 0.1 would miss on .NET 11.
/// </summary>
public class ExactNumberToDecimalTests
{
    [Theory]
    [InlineData(0.1, "0.1")]
    [InlineData(0.6, "0.6")]
    [InlineData(-2.5, "-2.5")]
    [InlineData(1e-5, "0.00001")]
    [InlineData(123456789.125, "123456789.125")]
    public void A_double_stands_for_its_shortest_round_trip_text(double value, string worth) =>
        Assert.Equal(decimal.Parse(worth, System.Globalization.CultureInfo.InvariantCulture), ExactNumber.ToDecimal(value));

    [Fact]
    public void A_float_stands_for_its_own_shortest_text_not_the_double_it_widens_to() =>
        Assert.Equal(0.1m, ExactNumber.ToDecimal(0.1f));

    [Fact]
    public void Other_numbers_convert_as_before() =>
        Assert.Equal(42m, ExactNumber.ToDecimal(42L));
}
