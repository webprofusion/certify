using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models.Providers;
using Certify.Providers.DNS.SimpleDNSPlus;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace Certify.Tests.Core.Unit.Tests
{
    [TestClass]
    public class DnsProviderSimpleDNSPlusTests
    {
        private sealed class RecordingHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

            public List<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = new();

            public RecordingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null
                    ? await request.Content.ReadAsStringAsync(cancellationToken)
                    : null;

                Requests.Add((request.Method, request.RequestUri, body));
                return _responder(request, body);
            }
        }

        private sealed class StubHttpClientProvider : IHttpClientProvider
        {
            private readonly HttpMessageHandler _handler;

            public StubHttpClientProvider(HttpMessageHandler handler) => _handler = handler;

            public HttpClient CreateClient() => new(_handler, disposeHandler: false);

            public HttpClient CreateClient(string userAgent = null, bool allowInvalidTls = false) => new(_handler, disposeHandler: false);

            public HttpClient CreateInternalClient() => new(_handler, disposeHandler: false);

            public HttpMessageHandler CreateHandler(bool allowInvalidTls = false) => _handler;

            public HttpMessageHandler CreateInternalHandler() => _handler;
        }

        private static async Task<DnsProviderSimpleDNSPlus> CreateInitializedProvider(HttpMessageHandler handler)
        {
            var provider = new DnsProviderSimpleDNSPlus();
            var credentials = new Dictionary<string, string>
            {
                ["authserver"] = "https://dns.example.local:8053",
                ["authkey"] = "user",
                ["authsecret"] = "pass"
            };

            var initialized = await provider.InitProvider(credentials, new Dictionary<string, string>(), new StubHttpClientProvider(handler));
            Assert.IsTrue(initialized);
            return provider;
        }

        private static HttpResponseMessage ZonesResponse(params string[] zoneNames)
        {
            var payload = new JArray(zoneNames.Select(z => new JObject
            {
                ["Name"] = z,
                ["Type"] = "primary"
            }));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json")
            };
        }

        [TestMethod, Description("DeleteRecord includes Data matching RecordValue and omits TTL so only that TXT record is removed")]
        public async Task DeleteRecord_IncludesRecordValueInPatchPayload()
        {
            var handler = new RecordingHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/zones")
                {
                    return ZonesResponse("example.com");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("2026121801", Encoding.UTF8, "application/json")
                };
            });

            using var provider = await CreateInitializedProvider(handler);

            var result = await provider.DeleteRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = "challenge-token-1"
            });

            Assert.IsTrue(result.IsSuccess, result.Message);

            var patch = handler.Requests.Single(r => r.Method.Method == "PATCH");
            Assert.AreEqual("https://dns.example.local:8053/v2/zones/example.com/records", patch.Uri.ToString());

            var items = JArray.Parse(patch.Body);
            Assert.AreEqual(1, items.Count);

            var item = (JObject)items[0];
            Assert.AreEqual("TXT", item.Value<string>("Type"));
            Assert.AreEqual("_acme-challenge.example.com", item.Value<string>("Name"));
            Assert.AreEqual("challenge-token-1", item.Value<string>("Data"));
            Assert.IsTrue(item.Value<bool>("Remove"));
            Assert.IsNull(item["TTL"], "TTL should be omitted when deleting a record");
        }

        [TestMethod, Description("Deleting one TXT value at a shared _acme-challenge name leaves other TXT values intact")]
        public async Task DeleteRecord_MultipleTxtValuesAtSameName_OnlyRemovesMatchingValue()
        {
            var zoneRecords = new List<(string Name, string Type, string Data)>();

            var handler = new RecordingHandler((req, body) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/zones")
                {
                    return ZonesResponse("example.com");
                }

                if (req.Method.Method == "PATCH" && req.RequestUri.AbsolutePath == "/v2/zones/example.com/records")
                {
                    foreach (JObject entry in JArray.Parse(body))
                    {
                        var name = entry.Value<string>("Name");
                        var type = entry.Value<string>("Type");
                        var data = entry.Value<string>("Data");
                        var remove = entry.Value<bool>("Remove");

                        if (remove)
                        {
                            // Match Simple DNS Plus API semantics: omitting Data removes all matching name+type records
                            zoneRecords.RemoveAll(r =>
                                string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(r.Type, type, StringComparison.OrdinalIgnoreCase)
                                && (data == null || string.Equals(r.Data, data, StringComparison.Ordinal)));
                        }
                        else
                        {
                            zoneRecords.Add((name, type, data));
                        }
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("2026121802", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var provider = await CreateInitializedProvider(handler);

            // Simulate apex + wildcard cert creating two TXT values at _acme-challenge.example.com
            var create1 = await provider.CreateRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = "token-apex"
            });
            var create2 = await provider.CreateRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = "token-wildcard"
            });

            Assert.IsTrue(create1.IsSuccess, create1.Message);
            Assert.IsTrue(create2.IsSuccess, create2.Message);
            Assert.AreEqual(2, zoneRecords.Count);

            // Cleanup after first identifier finishes validating
            var delete1 = await provider.DeleteRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = "token-apex"
            });

            Assert.IsTrue(delete1.IsSuccess, delete1.Message);
            Assert.AreEqual(1, zoneRecords.Count);
            Assert.AreEqual("token-wildcard", zoneRecords[0].Data);
        }

        [TestMethod, Description("DeleteRecord omits Data when RecordValue is empty so callers without a value keep existing wildcard-delete behaviour")]
        public async Task DeleteRecord_WithoutRecordValue_OmitsDataProperty()
        {
            var handler = new RecordingHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/zones")
                {
                    return ZonesResponse("example.com");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("2026121801", Encoding.UTF8, "application/json")
                };
            });

            using var provider = await CreateInitializedProvider(handler);

            var result = await provider.DeleteRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = null
            });

            Assert.IsTrue(result.IsSuccess, result.Message);

            var patch = handler.Requests.Single(r => r.Method.Method == "PATCH");
            var item = (JObject)JArray.Parse(patch.Body)[0];
            Assert.IsNull(item["Data"], "Data should be omitted when RecordValue is not supplied");
            Assert.IsTrue(item.Value<bool>("Remove"));
        }

        [TestMethod, Description("CreateRecord sends expected PATCH payload with Data, TTL and Remove=false")]
        public async Task CreateRecord_SendsExpectedPatchPayload()
        {
            var handler = new RecordingHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/zones")
                {
                    return ZonesResponse("example.com");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("2026121801", Encoding.UTF8, "application/json")
                };
            });

            using var provider = await CreateInitializedProvider(handler);

            var result = await provider.CreateRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = "challenge-token-1"
            });

            Assert.IsTrue(result.IsSuccess, result.Message);

            var patch = handler.Requests.Single(r => r.Method.Method == "PATCH");
            var item = (JObject)JArray.Parse(patch.Body)[0];
            Assert.AreEqual("TXT", item.Value<string>("Type"));
            Assert.AreEqual("_acme-challenge.example.com", item.Value<string>("Name"));
            Assert.AreEqual("challenge-token-1", item.Value<string>("Data"));
            Assert.AreEqual(600, item.Value<int>("TTL"));
            Assert.IsFalse(item.Value<bool>("Remove"));
        }

        [TestMethod, Description("DeleteRecord returns failure when the Simple DNS Plus API responds with an error")]
        public async Task DeleteRecord_ApiError_ReturnsFailure()
        {
            var handler = new RecordingHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/zones")
                {
                    return ZonesResponse("example.com");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("Zone not found", Encoding.UTF8, "text/plain")
                };
            });

            using var provider = await CreateInitializedProvider(handler);

            var result = await provider.DeleteRecord(new DnsRecord
            {
                ZoneId = "example.com",
                RecordName = "_acme-challenge.example.com",
                RecordType = "TXT",
                RecordValue = "challenge-token-1"
            });

            Assert.IsFalse(result.IsSuccess);
            StringAssert.Contains(result.Message, "NotFound");
        }
    }
}
