using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    private const string KafkaPackage = "Eolent.Kafka";

    private const string KafkaCompose = """
        # The Kafka broker of the development machine (the Kafka module, spec/kafka.md): docker compose -f compose.dev.yaml up -d
        # No TLS, no sign-in, and reachable from this machine only; never deploy it. Production connects to a broker of your own over TLS.
        services:
          kafka:
            image: apache/kafka:4.1.1
            ports:
              - "127.0.0.1:9092:9092"

        """;

    // eolent add kafka
    private static string? KafkaAdd(Session session, Args args)
    {
        var problem = Check(args, [], 2);
        if (problem is not null)
        {
            return problem;
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        if (HostWiring.FindHostProject(root, out var several) is not { } host)
        {
            session.Fail(several ?? "no *.Host project under src: the Kafka module goes into the host of an application (eolent new)");
            return null;
        }

        var folder = Path.GetDirectoryName(host)!;
        var program = Path.Combine(folder, "Program.cs");
        if (!File.Exists(program))
        {
            session.Fail(program + " does not exist: add modules.AddModule(new KafkaModule(builder.Configuration)) with the package " + KafkaPackage + " by hand");
            return null;
        }

        // The module's two jobs are queued jobs, so the host runs jobs.
        var jobsWired = WireJobsIntoHost(session, root);
        if (session.Failed)
        {
            return null;
        }

        var wired = false;
        if (File.ReadAllText(program).Contains("new KafkaModule(", StringComparison.Ordinal))
        {
            session.Skip("edit", program, "the host has the Kafka module already");
        }
        else
        {
            var props = Path.Combine(root, "Directory.Packages.props");
            session.Edit(host, "reference " + KafkaPackage, static xml => HostWiring.AddPackageReference(xml, KafkaPackage));
            if (session.Failed)
            {
                return null;
            }

            session.Edit(props, "the version of " + KafkaPackage, static xml => HostWiring.AddPackageVersion(xml, KafkaPackage));
            if (session.Failed)
            {
                return null;
            }

            wired = session.Edit(program, "the Kafka module", HostWiring.AddKafka);
            if (session.Failed)
            {
                return null;
            }
        }

        KafkaLicence(session, root);
        if (session.Failed)
        {
            return null;
        }

        KafkaImage(session, root);
        if (session.Failed)
        {
            return null;
        }

        KafkaDevelopment(session, root, folder);
        if (session.Failed)
        {
            return null;
        }

        var compose = Path.Combine(root, "compose.dev.yaml");
        if (File.Exists(compose))
        {
            session.Skip("create", compose, "the file exists and is kept; a development broker is the image apache/kafka on 127.0.0.1:9092");
        }
        else
        {
            session.WriteFile(compose, KafkaCompose);
        }

        if (wired || jobsWired)
        {
            session.Next.Add("eolent migrations add AddKafka   (the tables of the Kafka module" + (jobsWired ? " and the jobs module" : string.Empty) + "), then dotnet restore and commit the packages.lock.json files that change");
        }

        session.Next.Add("docker compose -f compose.dev.yaml up -d   (the development broker), then run the host: the events of your modules are written to the topic of Eolent:Kafka:TopicOut");
        session.Next.Add("to read a topic, add it to Eolent:Kafka:TopicsIn (Name, and Trusted: true or Tenant: <id>) with Eolent:Kafka:ConsumerGroup; in production set Brokers (TLS is required) and the secret setting Kafka.Sasl.Password");
        session.Next.Add("grant Kafka.Messages.Retry to the roles that may run a failed message again");
        session.Next.Add("trust: whoever reads the topic the application writes reads the events of all tenants. Erasure: set a retention on each topic and do not compact the one the application writes");
        return null;
    }

    private static void KafkaLicence(Session session, string root)
    {
        var notice = Path.Combine(root, "THIRD-PARTY.md");
        if (File.Exists(notice))
        {
            session.Edit(notice, "the licence of " + KafkaPackage, static text => HostWiring.AddLicenceRow(text, KafkaPackage, "Apache-2.0", "Kafka; its client Confluent.Kafka brings a native library with further licences (the package's THIRD-PARTY-NOTICES.md)"));
        }
        else
        {
            session.Skip("edit", notice, "the application has no THIRD-PARTY.md: list " + KafkaPackage + " (Apache-2.0) and what its THIRD-PARTY-NOTICES.md names in your licence list");
        }
    }

    // The client's native library needs the Cyrus SASL library, which the Alpine image of the template does not have: without it nothing is written or read.
    private static void KafkaImage(Session session, string root)
    {
        var dockerfile = Path.Combine(root, "Dockerfile");
        if (!File.Exists(dockerfile) || !File.ReadLines(dockerfile).Any(static l => l.TrimStart().StartsWith(HostWiring.AlpinePackages, StringComparison.Ordinal)))
        {
            session.Skip("edit", dockerfile, "no Dockerfile of the template: an Alpine image of the host needs the package libsasl (apk add --no-cache libsasl) for the Kafka client");
            return;
        }

        session.Edit(dockerfile, "the SASL library of the Kafka client", HostWiring.AddKafkaImagePackage);
    }

    // Development only: a broker without TLS on this machine, and the events of the application's modules written to one topic.
    private static void KafkaDevelopment(Session session, string root, string hostFolder)
    {
        var path = Path.Combine(hostFolder, "appsettings.Development.json");
        const string ByHand = "add Eolent:Kafka by hand: Brokers localhost:9092, SecurityProtocol Plaintext, TopicOut events, EventTypes one \"<module>.*\" for each module";
        if (!File.Exists(path))
        {
            session.Skip("edit", path, "the file does not exist: " + ByHand);
            return;
        }

        JsonObject? settings;
        try
        {
            settings = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (JsonException)
        {
            // Comments or other text that rewriting would lose.
            settings = null;
        }

        if (settings is null || settings["Eolent"] is not (null or JsonObject))
        {
            session.Skip("edit", path, "the file is not a plain JSON object: " + ByHand);
            return;
        }

        var eolent = settings["Eolent"] as JsonObject;
        if (eolent?["Kafka"] is not null)
        {
            session.Skip("edit", path, "Eolent:Kafka is set already");
            return;
        }

        if (eolent is null)
        {
            settings["Eolent"] = eolent = [];
        }

        var kafka = new JsonObject { ["Brokers"] = "localhost:9092", ["SecurityProtocol"] = "Plaintext" };
        var modules = ModuleNames(root);
        if (modules.Count > 0)
        {
            kafka["TopicOut"] = "events";
            kafka["EventTypes"] = new JsonArray([.. modules.Select(static m => (JsonNode)(m + ".*"))]);
        }
        else
        {
            session.Next.Add("the application has no module of its own yet, so nothing is written to a topic: after eolent module add, set Eolent:Kafka:TopicOut and EventTypes (\"<module>.*\") in " + path);
        }

        eolent["Kafka"] = kafka;
        session.ReplaceFile(path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n", "the development broker and the events that go to it (Eolent:Kafka)");
    }

    // The names in the manifests of the application's own modules: the first part of their event types.
    private static List<string> ModuleNames(string root)
    {
        var src = Path.Combine(root, "src");
        var names = new List<string>();
        foreach (var manifest in Directory.EnumerateFiles(src, "module.json", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, manifest).Split(Path.DirectorySeparatorChar);
            if (relative.Contains("bin") || relative.Contains("obj"))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(File.ReadAllText(manifest))?["name"] is JsonValue value && value.TryGetValue<string>(out var name))
                {
                    names.Add(name);
                }
            }
            catch (JsonException)
            {
                // A manifest that does not parse is reported by the build, not here.
            }
        }

        return [.. names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
}
