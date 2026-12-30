using System;
using System.Data.Common;
using System.Net.Sockets;
using Eolent.Kernel.Errors;

namespace Eolent.Kernel.Load;

// What an error that stops a load may say: its type and the database's code, never its message, which can repeat a value of the old data; and what to do about it.
internal static class LoadStopped
{
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        DbException? database = null;
        var socket = false;
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            database ??= cause as DbException;
            socket |= cause is SocketException;
        }

        var state = database?.SqlState;
        // The driver of SQL Server gives a number, not a state.
        var number = database is not null && database.GetType().GetProperty("Number")?.GetValue(database) is int n ? n : 0;
        var code = state ?? (number == 0 ? null : number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var name = exception.GetType().Name + (code is null ? string.Empty : " " + code) + (exception is EolentException own ? " " + own.Code : string.Empty);

        // A missing registration names types of the program only.
        if (exception is InvalidOperationException && (exception.Message.StartsWith("Unable to resolve service for type", StringComparison.Ordinal)
            || exception.Message.StartsWith("No service for type", StringComparison.Ordinal)))
        {
            return $"{name}.\n{exception.Message}\nThe load program lacks a registration that the host has: add it to Program.cs of the load project.";
        }

        var advice = state switch
        {
            "42P01" or "42703" => Migrations,
            "3D000" => "The database does not exist: check the connection string, or create it and apply the migrations.",
            "28P01" or "28000" => Login,
            "42501" => Rights,
            "53100" => "The database has no space left: make room, then run the command again.",
            "40001" or "40P01" or "55P03" => Again,
            { } other when other.StartsWith("08", StringComparison.Ordinal) => Unreachable,
            _ => number switch
            {
                207 or 208 => Migrations,
                4060 => "The database does not exist or the login may not open it: check the connection string.",
                18456 => Login,
                229 or 230 or 262 => Rights,
                1105 or 9002 => "The database has no space left: make room, then run the command again.",
                1205 => Again,
                _ => socket ? Unreachable : "What a run committed stays: run the same command again. If it stops at the same place, --verbose says where it was thrown.",
            },
        };
        return $"{name}.\n{advice}";
    }

    private const string Migrations = "A database lacks a table or column that the load needs: apply the application's migrations to its database (`dotnet ef database update`), and check that the mapping names columns that the old data has.";

    private const string Login = "A database refuses the login: check the user and the password in APP_CONNECTION (the application) or EOLENT_LOAD_SOURCE (the old data).";

    private const string Rights = "The user of a database lacks a right: give it, or name another user in the connection string.";

    private const string Again = "Other work in the database got in the way: run the same command again.";

    private const string Unreachable = "A database did not answer: check that it runs and that APP_CONNECTION (the application) and EOLENT_LOAD_SOURCE (the old data) name it, then run the command again.";
}
