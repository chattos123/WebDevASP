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

            // Global error handling: log details, return a generic message.
            app.UseExceptionHandler(errApp =>
            {
                errApp.Run(async context =>
                {
                    var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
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
