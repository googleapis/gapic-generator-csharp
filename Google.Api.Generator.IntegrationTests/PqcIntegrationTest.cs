// Copyright 2026 Google LLC
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     https://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using Google.Showcase.V1Beta1;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Google.Api.Generator.IntegrationTests
{
    public abstract class PqcTestBase : ShowcaseTestBase<EchoClient, EchoClientBuilder>
    {
        // OpenSSL has the ML-KEM-1024 TLS group from version 3.5.0, which OpenSSL reports as 0x30500000.
        private const long MinOpenSslVersionForMlKem1024 = 0x30500000L;

        // The OpenSSL version is only available on some platforms, so the Linux check must come first.
        private static bool HostOpenSslSupportsMlKem1024 =>
            OperatingSystem.IsLinux() && SafeEvpPKeyHandle.OpenSslVersion >= MinOpenSslVersionForMlKem1024;

        [SkippableFact]
        public async Task TestPqcNegotiation()
        {
            var client = CreateClient();
            const string content = "pqc-test";

            using var call = client.GrpcClient.EchoAsync(new EchoRequest { Content = content });
            var response = await call.ResponseAsync;
            Assert.Equal(content, response.Content);

            var allHeaders = (await call.ResponseHeadersAsync).Concat(call.GetTrailers());

            var clientSupportedGroupsEntry = Assert.Single(allHeaders, e => e.Key.Equals("x-showcase-tls-client-supported-groups", StringComparison.OrdinalIgnoreCase));
            var hasMlkem = clientSupportedGroupsEntry.Value.IndexOf("MLKEM", StringComparison.OrdinalIgnoreCase) >= 0;

            bool.TryParse(Environment.GetEnvironmentVariable("SHOWCASE_STRICT_PQC"), out var strictPqc);
            // Guard against CI environment regressions when strict mode is enabled; otherwise skip when the host lacks ML-KEM.
            Assert.True(!strictPqc || hasMlkem, $"SHOWCASE_STRICT_PQC is enabled, but host did not advertise ML-KEM. Advertised: {clientSupportedGroupsEntry.Value}");
            Skip.If(!hasMlkem, $"Skipping: We rely on the host OS for protocol support. Advertised: {clientSupportedGroupsEntry.Value}");

            var negotiatedGroupEntry = Assert.Single(allHeaders, e => e.Key.Equals("x-showcase-tls-group", StringComparison.OrdinalIgnoreCase));

            // 'MLKEM' substring confirms post-quantum encryption despite naming variations.
            // Note: If new post-quantum algorithms are standardized in the future, these assertions may require updating.
            // See https://en.wikipedia.org/wiki/Post-Quantum_Cryptography_Standardization
            Assert.Contains("MLKEM", negotiatedGroupEntry.Value, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Verifies that an unconfigured default client does not advertise pure ML-KEM-1024 (0x0202)
        /// and fails the TLS handshake against a server pinned to --tls-groups 0x0202.
        /// </summary>
        [SkippableFact]
        public async Task TestMlKem1024DefaultRejected()
        {
            Skip.If(
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENSSL_CONF")),
                "Skipping: negative default test must run without OPENSSL_CONF opt-in.");

            var client = CreateClient("SHOWCASE_MLKEM1024_ENDPOINT");
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                using var call = client.GrpcClient.EchoAsync(new EchoRequest { Content = "mlkem1024-negative-test" });
                await call.ResponseAsync;
            });

            var details = ex.ToString();
            Assert.DoesNotContain("RemoteCertificate", details, StringComparison.OrdinalIgnoreCase);

            // Require an explicit TLS handshake failure (alert 40 / no shared group) rather than a generic SSL/TLS error.
            // On Windows SChannel, TLS alert 40 surfaces as SEC_E_ALGORITHM_MISMATCH (0x80090331 / "common algorithm").
            var expectedPattern = OperatingSystem.IsLinux()
                ? new Regex("handshake", RegexOptions.IgnoreCase)
                : new Regex("handshake|common algorithm|0x80090331", RegexOptions.IgnoreCase);
            Assert.Matches(expectedPattern, details);
        }

        /// <summary>
        /// Verifies that applications on Linux (.NET 8+ with OpenSSL &gt;= 3.5.0) can opt into pure
        /// ML-KEM-1024 (0x0202) via process-level OPENSSL_CONF (Groups = MLKEM1024) across both
        /// gRPC (GrpcNetClientAdapter) and HTTP/REST (RestGrpcAdapter) without SDK API changes.
        /// </summary>
        // Platform / runtime limitations:
        // - .NET SslClientAuthenticationOptions exposes no managed property for TLS 1.3 named groups
        //   through .NET 10, so opt-in is process-wide via OPENSSL_CONF (set before libcrypto init).
        // - Windows SChannel currently exposes hybrid PQC curves (e.g. x25519_mlkem768) but not pure
        //   ML-KEM-1024 (0x0202), and macOS SecureTransport / Network.framework lacks 0x0202 opt-in.
        [SkippableFact]
        public async Task TestMlKem1024OptInNegotiation()
        {
            Skip.If(
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHOWCASE_MLKEM1024_ENDPOINT")),
                "Skipping: SHOWCASE_MLKEM1024_ENDPOINT is not set.");
            Skip.If(
                !OperatingSystem.IsLinux(),
                "Skipping: pure ML-KEM-1024 (0x0202) opt-in via OPENSSL_CONF is only supported on Linux (OpenSSL >= 3.5.0).");

            var opensslConf = Environment.GetEnvironmentVariable("OPENSSL_CONF");
            bool.TryParse(Environment.GetEnvironmentVariable("SHOWCASE_STRICT_PQC"), out var strictPqc);
            Assert.True(
                !strictPqc || !string.IsNullOrEmpty(opensslConf),
                "SHOWCASE_STRICT_PQC is enabled for ML-KEM-1024 opt-in, but OPENSSL_CONF is not set.");
            Skip.If(
                string.IsNullOrEmpty(opensslConf),
                "Skipping: OPENSSL_CONF is not set for ML-KEM-1024 opt-in.");

            // OPENSSL_CONF cannot opt in when the host OpenSSL does not have the ML-KEM-1024 group.
            // Guard against CI environment regressions when strict mode is enabled; otherwise skip.
            Assert.True(
                !strictPqc || HostOpenSslSupportsMlKem1024,
                "SHOWCASE_STRICT_PQC is enabled for ML-KEM-1024 opt-in, but the host OpenSSL is older than 3.5.0.");
            Skip.If(
                !HostOpenSslSupportsMlKem1024,
                "Skipping: ML-KEM-1024 opt-in requires OpenSSL >= 3.5.0 on the host.");

            var client = CreateClient("SHOWCASE_MLKEM1024_ENDPOINT");
            const string content = "pqc-mlkem1024-test";

            using var call = client.GrpcClient.EchoAsync(new EchoRequest { Content = content });
            var response = await call.ResponseAsync;
            Assert.Equal(content, response.Content);

            var allHeaders = (await call.ResponseHeadersAsync).Concat(call.GetTrailers()).ToList();

            var negotiatedGroupEntry = Assert.Single(allHeaders, e => e.Key.Equals("x-showcase-tls-group", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("MLKEM1024", negotiatedGroupEntry.Value, ignoreCase: true);

            var clientSupportedGroupsEntry = Assert.Single(allHeaders, e => e.Key.Equals("x-showcase-tls-client-supported-groups", StringComparison.OrdinalIgnoreCase));
            var supportedGroups = clientSupportedGroupsEntry.Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Contains("MLKEM1024", supportedGroups, StringComparer.OrdinalIgnoreCase);
        }

        public class PqcRestTest : PqcTestBase { }

        public class PqcGrpcTest : PqcTestBase { }
    }
}
