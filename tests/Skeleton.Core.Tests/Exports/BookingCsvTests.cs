using System.Text;
using Skeleton.Core.Conversation;
using Skeleton.Core.Exports;

namespace Skeleton.Core.Tests.Exports;

public sealed class BookingCsvTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"https://evil.example.com\")", "\"'=HYPERLINK(\"\"https://evil.example.com\"\")\"")]
    [InlineData("+1-555-0100", "\"'+1-555-0100\"")]
    [InlineData("-2+3", "\"'-2+3\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("\tTab", "\"'\tTab\"")]
    [InlineData("A \"quoted\" chain", "\"A \"\"quoted\"\" chain\"")]
    [InlineData("Line one, then a comma", "\"Line one, then a comma\"")]
    [InlineData("", "\"\"")]
    public void A_cell_is_quoted_and_never_runs_as_a_formula(string value, string expected)
    {
        BookingCsv.Cell(value).ShouldBe(expected);
    }

    [Fact]
    public void The_file_has_a_header_and_one_row_per_booking()
    {
        var booking = new ExportableBooking(
            Guid.Parse("3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11"),
            new DateTimeOffset(2026, 12, 17, 14, 5, 0, TimeSpan.Zero),
            new Dictionary<string, string>
            {
                [BookingForm.BikeType] = "road",
                [BookingForm.Issue] = "=cmd|' /C calc'!A0",
                [BookingForm.PreferredDay] = "tuesday",
                [BookingForm.Name] = "Riley Example",
                [BookingForm.Email] = "riley@example.com",
            },
            "wednesday");

        var lines = Encoding.UTF8.GetString(BookingCsv.Write([booking])).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        lines.Length.ShouldBe(2);
        lines[0].ShouldBe("\"Reference\",\"Requested at (UTC)\",\"Bike\",\"Issue\",\"Preferred day\",\"Name\",\"Email\",\"Confirmed day\"");
        lines[1].ShouldBe("\"3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11\",\"2026-12-17 14:05\",\"road\",\"'=cmd|' /C calc'!A0\",\"tuesday\",\"Riley Example\",\"riley@example.com\",\"wednesday\"");
    }

    [Fact]
    public void A_day_with_no_bookings_is_just_the_header()
    {
        Encoding.UTF8.GetString(BookingCsv.Write([])).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(1);
    }
}
