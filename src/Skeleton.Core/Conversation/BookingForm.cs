using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Skeleton.Core.Conversation;

// One field the assistant collects: its path, the question asked for it, the format the model
// is told to use and how code checks and normalizes what the model extracted.
public sealed class BookingField(string path, string question, string format, IReadOnlyList<string> options, Func<string, string?> normalize)
{
    public string Path { get; } = path;

    public string Question { get; } = question;

    public string Format { get; } = format;

    // A fixed set of answers, or empty for free text.
    public IReadOnlyList<string> Options { get; } = options;

    // The value as stored, or false when it isn't valid for this field.
    public bool TryNormalize(string? value, [NotNullWhen(true)] out string? normalized)
    {
        normalized = value is null ? null : normalize(value.Trim());
        return normalized is not null;
    }
}

// The example domain: a repair booking request for a bike shop. Fields are asked in this order;
// the model may fill several at once, and code decides which question comes next.
public sealed partial class BookingForm
{
    public const string BikeType = "bike.type";
    public const string Issue = "repair.issue";
    public const string PreferredDay = "booking.preferredDay";
    public const string Name = "customer.name";
    public const string Email = "customer.email";

    private static readonly string[] BikeTypes = ["road", "mountain", "hybrid", "e-bike", "kids"];
    private static readonly string[] Weekdays = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    public BookingForm(IReadOnlyList<BookingField> fields)
    {
        if (fields.Count == 0 || fields.Select(field => field.Path).Distinct(StringComparer.Ordinal).Count() != fields.Count)
        {
            throw new ArgumentException("A form needs at least one field and no path twice.", nameof(fields));
        }

        Fields = fields;
    }

    public static BookingForm Default { get; } = new(
    [
        new(BikeType, "What kind of bike is it: road, mountain, hybrid, e-bike or kids?", "one of the options", BikeTypes, OneOf(BikeTypes, ("ebike", "e-bike"), ("electric", "e-bike"))),
        new(Issue, "What needs fixing?", "the problem in the customer's words, 3 to 300 characters", [], Text(3, 300)),
        new(PreferredDay, "Which day would you like to drop it off? We take bikes Monday to Saturday.", "a weekday name, Monday to Saturday", Weekdays, OneOf(Weekdays)),
        new(Name, "What name should the booking be under?", "the customer's name as they gave it", [], PersonName),
        new(Email, "What email should the shop use to confirm?", "an email address", [], EmailAddress),
    ]);

    public IReadOnlyList<BookingField> Fields { get; }

    public BookingField? Find(string path) => Fields.FirstOrDefault(field => field.Path == path);

    private static Func<string, string?> OneOf(string[] options, params (string Alias, string Option)[] aliases) => value =>
    {
        var key = value.ToLowerInvariant();
        return options.FirstOrDefault(option => option == key) ?? aliases.FirstOrDefault(alias => alias.Alias == key).Option;
    };

    private static Func<string, string?> Text(int min, int max) => value =>
        value.Length >= min && value.Length <= max && !value.Any(char.IsControl) ? value : null;

    private static string? PersonName(string value) => NamePattern().IsMatch(value) ? value : null;

    private static string? EmailAddress(string value)
    {
        var email = value.ToLowerInvariant();
        return email.Length <= 254 && EmailPattern().IsMatch(email) ? email : null;
    }

    [GeneratedRegex(@"^\p{L}[\p{L} .'-]{1,99}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[a-z0-9._%+-]+@[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,}$")]
    private static partial Regex EmailPattern();
}
