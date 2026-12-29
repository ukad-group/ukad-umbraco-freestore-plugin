using System.Net;
using System.Net.Http.Json;
using Freestore.Api.Logging;
using Freestore.Data.Common;
using Freestore.Payment.Providers.NetsEasy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// <c>GET /api/v1/admin/logs</c> returns the lines of the whole process, every tenant's included, so it is the
/// superadmin's alone. It used to accept any API key, and the logged gateway request carried the token that proves
/// a payment webhook is genuine: a key of one tenant was enough to mark another tenant's order as paid.
/// </summary>
[Collection("DataStore")]
public class LogsEndpointAccessTests : IClassFixture<ApiFactory>
{
    private const string Logs = "api/v1/admin/logs";

    private readonly ApiFactory _api;

    public LogsEndpointAccessTests(ApiFactory api) => _api = api;

    [Fact]
    public async Task SuperAdmin_ReadsTheLog()
    {
        var response = await _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null).GetAsync(Logs);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("lastSequence", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(UserRoles.TenantAdmin)]
    [InlineData(UserRoles.TenantUser)]
    public async Task LoginOfOneTenant_Is403(string role)
    {
        var response = await _api.ClientWithJwt(role, ApiFactory.TenantA).GetAsync(Logs);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ApiKey_Is401()
    {
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync(Logs);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_Is401()
    {
        var response = await _api.CreateClient().GetAsync(Logs);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>
/// What <see cref="NetsEasyClient"/> writes to the log. The same lines reach the console and whatever collects it,
/// so the webhook token and the shopper's details must not be in them, whoever may read the endpoint above.
/// </summary>
public class NetsEasyRequestLoggingTests
{
    private const string WebhookToken = "0123456789abcdef0123456789abcdef";

    private static readonly string[] PersonalData =
        ["anna@shop.example", "Storgatan 1", "Lgh 1101", "11122", "Stockholm", "+46", "701234567", "Anna", "Svensson", "Svensson Bygg AB"];

    [Theory]
    [InlineData(HttpStatusCode.Created)]    // the Debug line
    [InlineData(HttpStatusCode.BadRequest)] // the Debug line, and the error that repeats the request
    public async Task TheLoggedRequest_HasNeitherTheWebhookTokenNorTheShoppersDetails(HttpStatusCode answer)
    {
        var (log, _) = await CreatePayment(answer);

        Assert.DoesNotContain(WebhookToken, log);
        Assert.All(PersonalData, value => Assert.DoesNotContain(value, log));
    }

    /// <summary>The line exists to tell "Nets ignored our prefill" from "we never sent one", so the fields stay visible.</summary>
    [Fact]
    public async Task TheLoggedRequest_StillShowsWhatWasSent()
    {
        var (log, _) = await CreatePayment(HttpStatusCode.Created);

        Assert.Contains("\"email\":\"***\"", log);
        Assert.Contains("\"postalCode\":\"***\"", log);
        Assert.Contains("\"authorization\":\"***\"", log);
        Assert.Contains("ORD-1", log);
        Assert.Contains("payment.charge.created.v2", log);
        Assert.Contains("https://api.example.com/webhook", log);
    }

    [Fact]
    public async Task WhatNetsReceives_IsNotMasked()
    {
        var (_, sent) = await CreatePayment(HttpStatusCode.Created);

        Assert.Contains(WebhookToken, sent);
        Assert.Contains("anna@shop.example", sent);
        Assert.DoesNotContain("***", sent);
    }

    [Fact]
    public async Task ARequestWithoutAConsumerOrWebhooks_IsLoggedAsItIs()
    {
        var (log, _) = await CreatePayment(HttpStatusCode.Created,
            new NetsCreatePaymentRequest { Order = new NetsOrder { Reference = "ORD-1" } });

        Assert.Contains("ORD-1", log);
        Assert.DoesNotContain("***", log);
    }

    private static async Task<(string Log, string Sent)> CreatePayment(HttpStatusCode answer, NetsCreatePaymentRequest? request = null)
    {
        var sent = "";
        var handler = new FakeHttpMessageHandler(message =>
        {
            sent = message.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(answer) { Content = JsonContent.Create(new { paymentId = "pay_1" }) };
        });

        await using var services = new ServiceCollection()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddMemoryLogger(null))
            .BuildServiceProvider();
        var client = new NetsEasyClient(new HttpClient(handler), services.GetRequiredService<ILogger<NetsEasyClient>>());

        await client.CreatePaymentAsync("secret-key", true, request ?? FullRequest());

        var lines = services.GetRequiredService<MemoryLogStore>().Read().Select(entry => entry.Message).ToList();
        Assert.Equal(answer == HttpStatusCode.Created ? 1 : 2, lines.Count); // nothing below passes on an empty log
        return (string.Join('\n', lines), sent);
    }

    private static NetsCreatePaymentRequest FullRequest() => new()
    {
        Order = new NetsOrder { Reference = "ORD-1", Amount = 1000, Currency = "SEK" },
        Checkout = new NetsCheckout
        {
            Consumer = new NetsConsumer
            {
                Email = "anna@shop.example",
                ShippingAddress = new NetsAddress
                {
                    AddressLine1 = "Storgatan 1", AddressLine2 = "Lgh 1101", PostalCode = "11122", City = "Stockholm", Country = "SWE"
                },
                PhoneNumber = new NetsPhone { Prefix = "+46", Number = "701234567" },
                PrivatePerson = new NetsPrivatePerson { FirstName = "Anna", LastName = "Svensson" },
                Company = new NetsCompany { Name = "Svensson Bygg AB", Contact = new NetsContact { FirstName = "Anna", LastName = "Svensson" } }
            }
        },
        Notifications = new NetsNotifications
        {
            Webhooks =
            [
                new NetsWebhookSubscription
                {
                    EventName = "payment.charge.created.v2", Url = "https://api.example.com/webhook", Authorization = WebhookToken
                },
                new NetsWebhookSubscription
                {
                    EventName = "payment.charge.failed", Url = "https://api.example.com/webhook", Authorization = WebhookToken
                }
            ]
        }
    };
}
