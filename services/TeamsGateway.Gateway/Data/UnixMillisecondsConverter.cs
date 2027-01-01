using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// DateTimeOffset ↔ Unix milliseconds (UTC). SQLite has no time type; storing a number makes comparing, sorting and
/// range queries integer operations, and the program converts it after reading.
/// Always UTC, without storing an offset (every time in this service is UTC); precise to the millisecond, as Teams'
/// timestamps are.
/// To read it in sqlite3: <c>datetime(ReceivedAt / 1000, 'unixepoch')</c>.
/// </summary>
public sealed class UnixMillisecondsConverter() : ValueConverter<DateTimeOffset, long>(
    value => value.ToUnixTimeMilliseconds(),
    milliseconds => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds));
