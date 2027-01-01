using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// Converts a DateTimeOffset to UTC before it is written to Postgres: <c>timestamptz</c> stores a point in time, and
/// Npgsql throws on a value whose offset is not 0.
/// Nearly every time in this service is UTC already; this is a safeguard (for example when a time from Teams has
/// another offset). What is read back is always UTC.
/// </summary>
public sealed class UtcConverter() : ValueConverter<DateTimeOffset, DateTimeOffset>(
    value => value.ToUniversalTime(),
    value => value);
