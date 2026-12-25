using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HospitalManagementSystem.Tests.Security
{
    public sealed class ProductionWebAppFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] =
                        Environment.GetEnvironmentVariable("HMS_TEST_PG_CONNECTION")
                        ?? "Host=localhost;Port=5433;Database=HospitalDB_Test;Username=postgres;Password=admin",
                    ["PrescriptionSecurity:SecretKey"] =
                        "dGVzdC1vbmx5LWhtYWMtc2VjcmV0LWtleS1mb3ItaW50ZWdyYXRpb24tdGVzdHMtMzItYnl0ZXM="
                });
            });
        }
    }

    public class HttpSecurityTests : IClassFixture<ProductionWebAppFactory>
    {
        private readonly ProductionWebAppFactory _factory;

        public HttpSecurityTests(ProductionWebAppFactory factory)
        {
            _factory = factory;
        }

        [Fact]
        public async Task HealthEndpoint_ReturnsOkAndSecurityHeaders()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            var response = await client.GetAsync("/health");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").First());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").First());
            Assert.True(response.Headers.Contains("Referrer-Policy"));
            Assert.True(response.Headers.Contains("Content-Security-Policy"));
        }

        [Fact]
        public async Task ProtectedEndpoint_AnonymousRequest_RedirectsToLogin()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            var response = await client.GetAsync("/Bills");

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Contains("/Auth/Login", response.Headers.Location?.ToString());
        }

        [Fact]
        public async Task Login_WithoutAntiforgeryToken_IsRejectedWith400()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            var response = await client.PostAsync(
                "/Auth/Login",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["username"] = "admin",
                    ["password"] = "WrongPassword123!"
                }));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Fact]
        public async Task MockLogin_InProduction_Returns404EvenWithValidCsrfToken()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
                BaseAddress = new Uri("https://localhost")
            });

            var loginHtml = await client.GetStringAsync("/Auth/Login");
            var match = Regex.Match(loginHtml, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
            Assert.True(match.Success, "Login page must emit an antiforgery token.");
            var token = match.Groups[1].Value;

            var response = await client.PostAsync(
                "/Auth/MockLogin",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["role"] = "Admin",
                    ["__RequestVerificationToken"] = token
                }));

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        [Fact]
        public async Task Login_RateLimiter_Returns429AfterBurst()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
                BaseAddress = new Uri("https://localhost")
            });

            var loginHtml = await client.GetStringAsync("/Auth/Login");
            var match = Regex.Match(loginHtml, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
            var token = match.Groups[1].Value;

            bool sawTooManyRequests = false;
            for (int i = 0; i < 15; i++)
            {
                var response = await client.PostAsync(
                    "/Auth/Login",
                    new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["username"] = "nonexistent-rate-limit-user",
                        ["password"] = "WrongPassword123!",
                        ["__RequestVerificationToken"] = token
                    }));

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    sawTooManyRequests = true;
                    break;
                }
            }

            Assert.True(sawTooManyRequests, "Expected HTTP 429 Too Many Requests after exceeding auth-login rate limit.");
        }

        [Fact]
        public async Task StaticAssets_AnonymousRequest_Returns200NotLoginRedirect()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            var cssResp = await client.GetAsync("/css/site.css");
            var jsResp = await client.GetAsync("/js/notifications.js");

            Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);
            Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        }

        [Fact]
        public async Task ResponseCompression_HtmlPageWithAcceptEncodingBr_ReturnsCompressedResponse()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            using var request = new HttpRequestMessage(HttpMethod.Get, "/Auth/Login");
            request.Headers.AcceptEncoding.ParseAdd("br, gzip");

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(
                response.Content.Headers.ContentEncoding.Contains("br") ||
                response.Content.Headers.ContentEncoding.Contains("gzip"),
                "Expected Brotli or Gzip Content-Encoding header on compressed HTML response.");
        }

        [Fact]
        public async Task PublicDoctorDirectory_AnonymousRequest_Returns200()
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            var response = await client.GetAsync("/Portal/Doctors");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("Find a Doctor", html);
        }
    }
}
