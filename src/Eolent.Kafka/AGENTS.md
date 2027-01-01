# AGENTS.md: the Kafka module

The optional module of spec/kafka.md and ADR 0049 of the hub, one package (`Eolent.Kafka`), because the licence exception for the client is for this package only: no other project may reference `Confluent.Kafka` or `librdkafka.redist` (a test checks).

- Out: `KafkaSubscriber` (an outbox subscriber of every type) stores a chosen event of a tenant in `eolent_kafka_messages` with an entry of the queued job `Kafka.Messages.Send`; the job writes it (key `<tenantid>/<subject>`) and removes the row.
- In: `KafkaConsumerService` reads; `KafkaIntake` applies section 3 and stores the claim (`eolent_kafka_claims`), the message and an entry of `Kafka.Messages.Handle` in one commit; only then is the offset committed. `HandleJob` calls the subscribers that name the type, never those of every type.
- A row whose last attempt failed has `FailedAt` and is removed by `KafkaPruner` once ended runs are removed too (`JobsOptions.RunRetention`); claims go after `DeduplicationWindow`.
- Tests: `tests/Eolent.Kafka.Tests` (settings, start without a broker, a real broker), `tests/Shared/KafkaContract` on PostgreSQL and SQL Server, and the categories "Kafka out" and "Kafka in" of the conformance suite against the sample.
