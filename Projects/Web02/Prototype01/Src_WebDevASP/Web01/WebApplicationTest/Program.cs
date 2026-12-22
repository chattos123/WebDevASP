using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using WebApplicationTest.Data;
using WebApplicationTest.Services;

namespace WebApplicationTest
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Logging with Serilog (console output).
            builder.Host.UseSerilog((ctx, cfg) => cfg
                .ReadFrom.Configuration(ctx.Configuration)
                .Enrich.FromLogContext()
                .WriteTo.Console(outputTemplate:
                    "[{Timestamp:HH:mm:ss} {Level:u3}] [{CorrelationId}] {Message:lj}{NewLine}{Exception}"));

            builder.Services.AddDbContext<AppDbContext>(o =>
                o.UseSqlite(builder.Configuration.GetConnectionString("Default") ?? "Data Source=shop.db"));

            // Register services.
            builder.Services.AddScoped<TokenService>();
            builder.Services.AddSingleton<PaymentGatewayService>();
            builder.Services.AddHostedService<PaymentExpirySweeper>();
            builder.Services.AddHostedService<EmailOutboxDispatcher>();
            builder.Services.AddSingleton<IEmailSender, LoggingEmailSender>();

            // In-memory cache; can be swapped for Redis later without code changes.
            builder.Services.AddMemoryCache();
            builder.Services.AddSingleton<ICacheService, CacheService>();

            // Rate limit login, registration and password reset.
            // issue05: The rate limiter is applied globally, but we only want it on auth endpoints.
            // We can use a named policy and apply it to the auth endpoints.
            /*
             * AddFixedWindowLimiter("auth", ...) creates one shared counter for the whole policy. 
             *It is not per user and not per IP. Every request to login, register, forgot-password 
             *and reset-password counts against the same 10 requests per minute.

            This has two bad effects:

            One person can block everyone. A single client sending 10 requests a minute makes 
            every other customer's login and registration return 429. This is a trivial denial 
            of service on your login page.
            It does not protect individual accounts. An attacker is not limited per IP. They only need to stay within the global limit while the real customers are the ones who get blocked.

            */
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddFixedWindowLimiter("auth", opt =>
                {
                    opt.PermitLimit = 10;
                    opt.Window = TimeSpan.FromMinutes(1);
                    opt.QueueLimit = 0;
                });
            });

            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidateAudience = true,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        ValidIssuer = builder.Configuration["Jwt:Issuer"],
                        ValidAudience = builder.Configuration["Jwt:Audience"],
                        // issue01: hardcode the key for now, but in production,
                        // use a secure secret store.-in progress
                        IssuerSigningKey = new SymmetricSecurityKey(
                            Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!))
                    };
                });
            // Role-based authorization (Customer, Admin).
            builder.Services.AddAuthorization();

            builder.Services.AddControllers();
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(options =>
            {
                options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    In = ParameterLocation.Header,
                    Description = "Paste only the JWT token (Swagger adds the 'Bearer ' prefix)."
                });
                options.AddSecurityRequirement(new OpenApiSecurityRequirement
                {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            new string[] { }
        }
                });
            });

            // Health check for the app and database.
            builder.Services.AddHealthChecks()
                .AddDbContextCheck<AppDbContext>("database");

            var app = builder.Build();

            using (var scope = app.Services.CreateScope())
            {
                DbSeeder.Seed(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            }

            // Log propagation: assign/propagate X-Correlation-Id first so every
            // later middleware and log line carries it.
            app.UseMiddleware<CorrelationIdMiddleware>();

            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }
            else
            {
                // Use HSTS outside development.
                app.UseHsts();
            }

            // issue02: every exception is ending up as 500.
            // A cancelled request is logged as an error. If the user closes the tab, an OperationCanceledException is thrown.
            // It gets logged at Error level and answered with a 500 that nobody receives. This adds noise and false alarms.
            // Global error handling: log details, return a generic message.
            // issue03: The response has no correlation id. You built X-Correlation-Id (it is in the logs and the response header), but the JSON
            // body only says "An unexpected error occurred". A user cannot quote an id to support unless they inspect headers.
            app.UseExceptionHandler(errApp =>
            {
                errApp.Run(async context =>
                {
                    var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
                    //issue 01: instead of static Log, use ILogger<T> to log the exception.
                    //This allows for better logging and dependency injection.
                    if (feature?.Error is Exception ex)
                        Log.Error(ex, "Unhandled exception for {Path}", context.Request.Path);

                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"message\":\"An unexpected error occurred. Please try again later.\"}");
                });
            });

            // Redirect to HTTPS.
            app.UseHttpsRedirection();

            app.UseDefaultFiles();
            app.UseStaticFiles();

            app.UseSerilogRequestLogging(); // Per-request logs.

            app.UseRateLimiter();

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapControllers();

            // Health check endpoint.
            app.MapHealthChecks("/health");

            app.MapFallbackToFile("index.html");

            app.Run();
        }
    }
}
