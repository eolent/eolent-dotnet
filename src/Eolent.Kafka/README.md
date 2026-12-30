# Eolent.Kafka

The optional Kafka module of [Eolent](https://github.com/eolent/eolent): it writes chosen events of the application to one Apache Kafka topic, and reads topics into events the modules handle. Modules publish and subscribe as before. Contract: [spec/kafka.md](https://github.com/eolent/eolent/blob/main/spec/kafka.md).

Add it to an application with `eolent add kafka`, or by hand: the package, `modules.AddModule(new KafkaModule(builder.Configuration))`, the jobs module and a migration. An Alpine image needs the Cyrus SASL library (`apk add libsasl`): the client's native library does not load without it.

Before you add it, read [THIRD-PARTY-NOTICES.md](https://github.com/eolent/eolent-dotnet/blob/main/src/Eolent.Kafka/THIRD-PARTY-NOTICES.md): the client's native library has licences that the rest of Eolent does not.

**Trust.** A topic is for systems that you, the operator, trust. Whoever can read the topic the application writes to reads the events of all tenants; whoever can write to a topic it reads can act in every tenant that topic is for. A tenant's own systems get webhooks, not a topic.

**Erasure.** What was written to a topic cannot be taken back: set a retention on each topic, and do not compact the topic the application writes to.
