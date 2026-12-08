// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class AccountSql
{
    internal static SqlCommand Command(SqlConnection db, string sql, SqlTransaction? tx = null, params (string Name, object? Value)[] parameters)
    {
        var command = new SqlCommand(sql, db, tx);
        foreach (var (name, value) in parameters)
        {
            if (value is string text) command.Parameters.Add("@" + name, SqlDbType.NVarChar, text.Length <= 4000 ? Math.Max(1,text.Length) : -1).Value = text;
            else if (value is null) command.Parameters.Add("@" + name, SqlDbType.NVarChar, 1).Value = DBNull.Value;
            else command.Parameters.AddWithValue("@" + name, value);
        }
        return command;
    }

    internal static DateTimeOffset Utc(object? value) => value switch
    {
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        DateTimeOffset dto => dto.ToUniversalTime(),
        _ => throw new DataException("Expected a SQL UTC timestamp.")
    };

    internal static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    // Only use with explicitly selected, client-visible columns. JSON values must not be emitted as quoted strings.
    internal static Dictionary<string,object?> Row(SqlDataReader reader, params string[] jsonColumns)
    {
        var result = new Dictionary<string,object?>(StringComparer.Ordinal);
        for (int i=0; i<reader.FieldCount; i++)
        {
            string name = reader.GetName(i);
            object? value = reader.IsDBNull(i) ? null : reader.GetValue(i);
            if (value is DateTime or DateTimeOffset) value = Utc(value);
            if (value is string json && jsonColumns.Contains(name)) value = JsonSerializer.Deserialize<JsonElement>(json);
            if (value is long id && (name == "id" || name.EndsWith("_id", StringComparison.Ordinal))) value = Id(id);
            result[name] = value;
        }
        return result;
    }
}
