using System;
using Microsoft.Extensions.Configuration;
using MongoDB.Driver;

namespace Eolent.MongoDb;

/// <summary>The settings of the MongoDB connection (spec/mongodb.md section 1), the deployment's, configuration section <c>Eolent:MongoDb</c>.</summary>
public sealed class MongoDbOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Eolent:MongoDb";

    /// <summary>Where MongoDB is and how to sign in. A secret of the deployment: it is never logged.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>The one database the application uses.</summary>
    public string Database { get; set; } = string.Empty;

    /// <summary>Reads the section <see cref="Section"/>.</summary>
    public static MongoDbOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        return new MongoDbOptions { ConnectionString = section["ConnectionString"] ?? string.Empty, Database = section["Database"] ?? string.Empty };
    }

    // Reads the address without asking anyone: for mongodb+srv the driver's settings ask the DNS at once, and the application must start without it, so they are
    // made at the first use. The driver's own parse error would quote the connection string, password included, so it is not passed on.
    internal MongoUrl Url()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString) || string.IsNullOrWhiteSpace(Database))
        {
            throw new InvalidOperationException("MongoDB needs " + Section + ":ConnectionString and " + Section + ":Database.");
        }

        try
        {
            return new MongoUrl(ConnectionString);
        }
        catch (Exception exception) when (exception is MongoConfigurationException or ArgumentException or FormatException)
        {
            throw new InvalidOperationException("The connection string in " + Section + ":ConnectionString is not one the MongoDB driver can read.");
        }
    }
}
