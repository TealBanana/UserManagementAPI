using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// In-memory user store using a List<T>
var users = new List<User>();
var usersLock = new object();
var nextId = 0;

// Seed some sample users
var alice = new User(Interlocked.Increment(ref nextId), "Alice", "alice@example.com");
var bob = new User(Interlocked.Increment(ref nextId), "Bob", "bob@example.com");
lock (usersLock)
{
    users.Add(alice);
    users.Add(bob);
}

// Global exception handling middleware - returns consistent JSON error responses
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled exception");
        if (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";
            var payload = JsonSerializer.Serialize(new { error = "Internal server error." });
            await context.Response.WriteAsync(payload);
        }
        else
        {
            // If response already started, rethrow so the server can handle it
            throw;
        }
    }
});

// Simple token-based authentication middleware (runs after error handler)
var apiToken = builder.Configuration["ApiToken"] ?? Environment.GetEnvironmentVariable("API_TOKEN") ?? "dev-secret-token";
app.Use(async (context, next) =>
{
    var req = context.Request;
    if (req.Path.StartsWithSegments("/users", StringComparison.OrdinalIgnoreCase))
    {
        string token = null;
        if (req.Headers.TryGetValue("Authorization", out var auth))
        {
            var s = auth.ToString();
            const string bearer = "Bearer ";
            if (s.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)) token = s.Substring(bearer.Length).Trim();
        }
        if (string.IsNullOrEmpty(token) && req.Headers.TryGetValue("X-Api-Key", out var key)) token = key.ToString();

        if (string.IsNullOrEmpty(token) || token != apiToken)
        {
            app.Logger.LogWarning("Unauthorized request to {path}", req.Path);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = "Unauthorized." }));
            return;
        }
    }

    await next();
});

// Request/Response logging middleware (runs after authentication)
app.Use(async (context, next) =>
{
    var logger = app.Logger;
    var req = context.Request;
    var requestInfo = $"{req.Method} {req.Path}{req.QueryString}";
    logger.LogInformation("Incoming request: {info}", requestInfo);

    // Read request body (if any) for logging - enable buffering so downstream can still read
    if (req.ContentLength > 0)
    {
        req.EnableBuffering();
        using var reader = new StreamReader(req.Body, Encoding.UTF8, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        req.Body.Position = 0;
        if (!string.IsNullOrWhiteSpace(body)) logger.LogInformation("Request Body: {body}", body);
    }

    // Capture response body
    var originalBody = context.Response.Body;
    using var memStream = new MemoryStream();
    context.Response.Body = memStream;

    await next();

    memStream.Position = 0;
    var responseBody = await new StreamReader(memStream).ReadToEndAsync();
    memStream.Position = 0;
    await memStream.CopyToAsync(originalBody);
    context.Response.Body = originalBody;

    logger.LogInformation("Outgoing response: {status} {body}", context.Response.StatusCode, responseBody);
    // Also log concise request/response summary: method, path, status
    logger.LogInformation("Request {Method} {Path} responded {StatusCode}", req.Method, req.Path, context.Response.StatusCode);
});

app.MapGet("/", () => "Hello World!");

// CRUD endpoints for users

// Get all users
app.MapGet("/users", () =>
{
    try
    {
        lock (usersLock) return Results.Ok(users.ToArray());
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message);
    }
});

// Get user by id
app.MapGet("/users/{id:int}", (int id) =>
{
    try
    {
        lock (usersLock)
        {
            var user = users.Find(u => u.Id == id);
            return user is not null ? Results.Ok(user) : Results.NotFound();
        }
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message);
    }
});

// Create a new user
app.MapPost("/users", (UserCreate create) =>
{
    try
    {
        // simple validation: name and email cannot be null/empty/whitespace
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(create?.Name)) errors.Add("Name is required.");
        if (string.IsNullOrWhiteSpace(create?.Email)) errors.Add("Email is required.");
        // validate email format
        if (!string.IsNullOrWhiteSpace(create?.Email))
        {
            var emailValidator = new EmailAddressAttribute();
            if (!emailValidator.IsValid(create.Email)) errors.Add("Email is not a valid email address.");
        }
        if (errors.Count > 0) return Results.BadRequest(new { errors });

        var id = Interlocked.Increment(ref nextId);
        var user = new User(id, create.Name, create.Email);
        lock (usersLock)
        {
            users.Add(user);
        }
        return Results.Created($"/users/{id}", user);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message);
    }
});

// Update an existing user
app.MapPut("/users/{id:int}", (int id, UserUpdate update) =>
{
    try
    {
        // validation
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(update?.Name)) errors.Add("Name is required.");
        if (string.IsNullOrWhiteSpace(update?.Email)) errors.Add("Email is required.");
        // validate email format
        if (!string.IsNullOrWhiteSpace(update?.Email))
        {
            var emailValidator = new EmailAddressAttribute();
            if (!emailValidator.IsValid(update.Email)) errors.Add("Email is not a valid email address.");
        }
        if (errors.Count > 0) return Results.BadRequest(new { errors });

        lock (usersLock)
        {
            var index = users.FindIndex(u => u.Id == id);
            if (index == -1) return Results.NotFound();
            // update existing user
            users[index].Name = update.Name;
            users[index].Email = update.Email;
            return Results.Ok(users[index]);
        }
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message);
    }
});

// Delete a user
app.MapDelete("/users/{id:int}", (int id) =>
{
    try
    {
        lock (usersLock)
        {
            var removed = users.RemoveAll(u => u.Id == id) > 0;
            return removed ? Results.NoContent() : Results.NotFound();
        }
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message);
    }
});

app.Run();

// DTOs / Records
public class User
{
    public int Id { get; set; }
    public string Name { get; set; }
    public string Email { get; set; }

    public User(int id, string name, string email)
    {
        Id = id;
        Name = name;
        Email = email;
    }
}

public record UserCreate(string Name, string Email);
public record UserUpdate(string Name, string Email);
