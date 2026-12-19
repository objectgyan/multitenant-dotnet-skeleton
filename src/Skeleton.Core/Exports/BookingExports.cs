using System.Globalization;
using System.Text;
using Skeleton.Core.Conversation;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Exports;

// One day's booking requests for one tenant, as a CSV file in that tenant's own Blob container.
// The path is fixed when the export is made and stored with it; a download link names only the
// export's ID, never a path (README checkpoint 14).
public sealed record BookingExport(Guid Id, DateOnly Day, string Path, int Rows, DateTimeOffset CreatedAt)
{
    public string FileName => $"bookings-{Day:yyyy-MM-dd}.csv";

    public static string PathFor(DateOnly day) => $"exports/bookings-{day:yyyy-MM-dd}.csv";
}

// A requested booking as it goes into an export.
public sealed record ExportableBooking(Guid Reference, DateTimeOffset CreatedAt, IReadOnlyDictionary<string, string> Values, string? ConfirmedDay);

// Exports and the bookings they're made from, always read and written as one tenant.
public interface IBookingExports
{
    // The tenant's requested bookings from sessions started on that day (UTC), oldest first.
    Task<IReadOnlyList<ExportableBooking>> RequestedOnAsync(TenantContext tenant, DateOnly day, int max, CancellationToken cancellationToken);

    Task<BookingExport?> FindByDayAsync(TenantContext tenant, DateOnly day, CancellationToken cancellationToken);

    // Null when the export isn't this tenant's, or no longer exists.
    Task<BookingExport?> FindAsync(TenantContext tenant, Guid exportId, CancellationToken cancellationToken);

    // Records the export once per tenant and day; a second run for the same day gets the first's.
    Task<BookingExport> RecordAsync(TenantContext tenant, DateOnly day, string path, int rows, DateTimeOffset now, CancellationToken cancellationToken);
}

// CSV for spreadsheets: every value quoted, and a value a spreadsheet would run as a formula
// (starting with =, +, -, @, tab or carriage return) prefixed with an apostrophe. The customer
// wrote the issue and the name, so they're treated as hostile.
public static class BookingCsv
{
    public static readonly IReadOnlyList<(string Header, string Path)> Columns =
    [
        ("Bike", BookingForm.BikeType),
        ("Issue", BookingForm.Issue),
        ("Preferred day", BookingForm.PreferredDay),
        ("Name", BookingForm.Name),
        ("Email", BookingForm.Email),
    ];

    public static byte[] Write(IEnumerable<ExportableBooking> bookings)
    {
        ArgumentNullException.ThrowIfNull(bookings);
        var csv = new StringBuilder();
        Row(csv, ["Reference", "Requested at (UTC)", .. Columns.Select(column => column.Header), "Confirmed day"]);
        foreach (var booking in bookings)
        {
            Row(csv,
            [
                booking.Reference.ToString("D"),
                booking.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                .. Columns.Select(column => booking.Values.GetValueOrDefault(column.Path) ?? ""),
                booking.ConfirmedDay ?? "",
            ]);
        }

        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    public static string Cell(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var safe = value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;
        return "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static void Row(StringBuilder csv, IEnumerable<string> cells) => csv.Append(string.Join(',', cells.Select(Cell))).Append("\r\n");
}

// Each tenant's export of yesterday's booking requests (UTC), made once: it reads the tenant's
// sessions as the tenant and writes only to the tenant's own container, so an export can't hold
// another tenant's bookings or land where another tenant could read it.
public sealed class BookingExportJob(IBookingExports exports, ITenantFileStore files, TimeProvider time) : ITenantJob
{
    // The most bookings in one day's export.
    public const int MaxRows = 10_000;

    public string Name => "booking-exports";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task<int> RunAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime).AddDays(-1);
        return await ExportAsync(tenant, day, cancellationToken).ConfigureAwait(false) is null ? 0 : 1;
    }

    // Null when the day is already exported.
    public async Task<BookingExport?> ExportAsync(TenantContext tenant, DateOnly day, CancellationToken cancellationToken)
    {
        if (await exports.FindByDayAsync(tenant, day, cancellationToken).ConfigureAwait(false) is not null)
        {
            return null;
        }

        var bookings = await exports.RequestedOnAsync(tenant, day, MaxRows, cancellationToken).ConfigureAwait(false);
        var path = BookingExport.PathFor(day);

        // The file first, then the row: a link can only be made for an export whose file exists.
        using (var content = new MemoryStream(BookingCsv.Write(bookings)))
        {
            await files.WriteAsync(tenant, path, content, cancellationToken).ConfigureAwait(false);
        }

        return await exports.RecordAsync(tenant, day, path, bookings.Count, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    }
}
