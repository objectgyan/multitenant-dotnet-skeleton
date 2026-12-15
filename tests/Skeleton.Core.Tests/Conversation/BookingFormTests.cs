using Skeleton.Core.Conversation;

namespace Skeleton.Core.Tests.Conversation;

public sealed class BookingFormTests
{
    private static string? Normalize(string path, string value) =>
        BookingForm.Default.Find(path)!.TryNormalize(value, out var normalized) ? normalized : null;

    [Theory]
    [InlineData(BookingForm.BikeType, " Mountain ", "mountain")]
    [InlineData(BookingForm.BikeType, "ebike", "e-bike")]
    [InlineData(BookingForm.BikeType, "electric", "e-bike")]
    [InlineData(BookingForm.PreferredDay, "SATURDAY", "saturday")]
    [InlineData(BookingForm.Name, "Robin O'Example-Smith", "Robin O'Example-Smith")]
    [InlineData(BookingForm.Email, " Robin.Example+bikes@Example.com ", "robin.example+bikes@example.com")]
    [InlineData(BookingForm.Issue, "gears skip on the big cog", "gears skip on the big cog")]
    public void Valid_values_are_normalized(string path, string value, string expected) =>
        Normalize(path, value).ShouldBe(expected);

    [Theory]
    [InlineData(BookingForm.BikeType, "unicycle")]
    [InlineData(BookingForm.PreferredDay, "sunday")]
    [InlineData(BookingForm.PreferredDay, "tomorrow")]
    [InlineData(BookingForm.Name, "R")]
    [InlineData(BookingForm.Name, "<script>")]
    [InlineData(BookingForm.Email, "robin@")]
    [InlineData(BookingForm.Email, "robin example@example.com")]
    [InlineData(BookingForm.Issue, "no")]
    public void Invalid_values_are_refused(string path, string value) =>
        Normalize(path, value).ShouldBeNull();

    [Fact]
    public void Fields_are_asked_in_a_fixed_order() =>
        BookingForm.Default.Fields.Select(field => field.Path).ShouldBe(
            [BookingForm.BikeType, BookingForm.Issue, BookingForm.PreferredDay, BookingForm.Name, BookingForm.Email]);

    [Fact]
    public void A_form_cant_name_a_field_twice()
    {
        var field = BookingForm.Default.Fields[0];

        Should.Throw<ArgumentException>(() => new BookingForm([field, field]));
        Should.Throw<ArgumentException>(() => new BookingForm([]));
    }
}
