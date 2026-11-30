using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using WebhookInbox.Api;
using WebhookInbox.Application.Exceptions;
using WebhookInbox.Domain.Enums;
using WebhookInbox.Domain.Exceptions;

namespace WebhookInbox.Tests.Api;

public class GlobalExceptionHandlerTests
{
    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "WebhookInbox.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static async Task<(bool Handled, int Status, JsonElement Body)> HandleAsync(
        Exception exception, string environmentName = "Production")
    {
        var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var handler = new GlobalExceptionHandler(
            services.GetRequiredService<IProblemDetailsService>(),
            new FakeHostEnvironment(environmentName),
            NullLogger<GlobalExceptionHandler>.Instance);

        var handled = await handler.TryHandleAsync(context, exception, CancellationToken.None);

        context.Response.Body.Position = 0;
        var body = await JsonDocument.ParseAsync(context.Response.Body);
        return (handled, context.Response.StatusCode, body.RootElement.Clone());
    }

    public static TheoryData<Exception, int> ClientErrors => new()
    {
        { new EventNotFoundException("evt_1"), StatusCodes.Status404NotFound },
        { new InvalidEventTransitionException(EventStatus.Processed, "StartProcessing"), StatusCodes.Status409Conflict },
        { new ProcessingNotTimedOutException(DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5)), StatusCodes.Status409Conflict },
        { new ConcurrencyConflictException("evt_1"), StatusCodes.Status409Conflict },
        { new DuplicateEventException("evt_1"), StatusCodes.Status409Conflict },
        { new ArgumentException("bad argument"), StatusCodes.Status400BadRequest },
        { new ArgumentOutOfRangeException("page", 0, "page out of range"), StatusCodes.Status400BadRequest },
    };

    [Theory]
    [MemberData(nameof(ClientErrors))]
    public async Task TryHandleAsync_KnownException_WritesExpectedStatusAndMessageAsDetail(
        Exception exception, int expectedStatus)
    {
        var (handled, status, body) = await HandleAsync(exception);

        Assert.True(handled);
        Assert.Equal(expectedStatus, status);
        Assert.Equal(expectedStatus, body.GetProperty("status").GetInt32());
        Assert.Equal(exception.Message, body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task TryHandleAsync_UnexpectedException_InDevelopment_Returns500WithDetail()
    {
        var (handled, status, body) = await HandleAsync(new InvalidOperationException("secret internals"), "Development");

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, status);
        Assert.Equal("An unexpected error occurred", body.GetProperty("title").GetString());
        Assert.Equal("secret internals", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task TryHandleAsync_UnexpectedException_InProduction_Returns500WithoutDetail()
    {
        var (handled, status, body) = await HandleAsync(new InvalidOperationException("secret internals"), "Production");

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, status);
        Assert.Equal("An unexpected error occurred", body.GetProperty("title").GetString());
        Assert.False(body.TryGetProperty("detail", out _));
        Assert.DoesNotContain("secret internals", body.ToString());
    }
}
