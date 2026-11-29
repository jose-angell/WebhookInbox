using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using WebhookInbox.Api;
using WebhookInbox.Application.Abstractions;
using WebhookInbox.Application.Services;
using WebhookInbox.Domain.Repositories;
using WebhookInbox.Domain.Services;
using WebhookInbox.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddDbContext<AppDbContext>(options =>
    options
        .UseNpgsql(builder.Configuration.GetConnectionString("WebhookInbox"))
        .UseSnakeCaseNamingConvention());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IInboxEventRepository, EfInboxEventRepository>();
builder.Services.AddScoped<InboxEventRegistrar>();
builder.Services.AddScoped<IInboxEventProcessor, NoOpInboxEventProcessor>();
builder.Services.AddScoped<InboxEventService>();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

// Configure the HTTP request pipeline.

app.UseExceptionHandler();

app.UseHttpsRedirection();

app.MapInboxEndpoints();

app.Run();
