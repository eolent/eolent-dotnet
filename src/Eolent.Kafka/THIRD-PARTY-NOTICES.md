# Third-party parts of Eolent.Kafka

Eolent.Kafka (Apache-2.0) depends on the Kafka client `Confluent.Kafka` 2.16.0 (Apache-2.0, Confluent Inc.) and on its native library in `librdkafka.redist` 2.16.0. Eolent does not contain their code; NuGet fetches them, and a published application carries the native binaries of its platform. The licences inside them go beyond the list of the platform's dependency policy (hub ADR 0005), which accepts them for this package only. Whoever distributes an application that uses this package distributes these parts too.

The texts for librdkafka and the code compiled into it are in the file `LICENSES.txt` of the `librdkafka.redist` package: librdkafka (BSD-2-Clause) with cJSON (MIT), crc32c (Zlib), FNV-1a (public domain), HdrHistogram (BSD-2-Clause), lz4 (BSD-2-Clause), murmur2 (public domain), nanopb (Zlib), the OpenTelemetry protocol definitions (Apache-2.0), pycrc (MIT), queue.h (BSD-3-Clause), a regular expression library (public domain), snappy (BSD-3-Clause), tinycthread (Zlib) and wingetopt (ISC, BSD-2-Clause).

Native parts found in the binaries of `librdkafka.redist` 2.16.0 (read from the files on 2026-12-30), whose licence texts `LICENSES.txt` does not hold:

| Part | Version | Licence | Where | Licence text |
|---|---|---|---|---|
| OpenSSL | 3.5.8 (Linux, macOS), 3.6.3 (Windows) | Apache-2.0 | compiled in; on Windows `libcrypto`, `libssl` | <https://www.openssl.org/source/license.html> |
| zlib | 1.3.2 | Zlib | compiled in; on Windows `z.dll` | <https://zlib.net/zlib_license.html> |
| Zstandard | 1.5.7 | BSD-3-Clause | compiled in (Linux); on Windows `zstd.dll` | <https://github.com/facebook/zstd/blob/dev/LICENSE> |
| libcurl | 8.21.0 (Windows); not readable from the Linux and macOS binaries | curl licence | compiled in; on Windows `libcurl.dll` | <https://curl.se/docs/copyright.html> |
| Microsoft Visual C++ runtime | as in the package | Microsoft Software License Terms | Windows: `vcruntime140.dll`, `msvcp140.dll` | <https://visualstudio.microsoft.com/license-terms/> |

The Linux and macOS binaries use the system's Cyrus SASL library (BSD with attribution), which is not part of the package: an Alpine image installs it (`libsasl`), and whoever distributes that image distributes it too. After an update of the client, read the binaries again and correct this file.
