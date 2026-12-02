using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using SmtpEngine.API.Security;
using SmtpEngine.Infrastructure;
using SmtpEngine.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = 30 * 1024 * 1024; // 30 MB HTTP request cap
});

builder.Services.AddRateLimiter(rate =>
{
    rate.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rate.AddFixedWindowLimiter("auth-policy", opt =>
    {
        opt.Window = TimeSpan.FromMinutes(1);
        opt.PermitLimit = int.TryParse(builder.Configuration["RateLimiting:AuthPerMinute"], out var authLimit) ? authLimit : 30;
        opt.QueueLimit = 0;
    });
    rate.AddFixedWindowLimiter("send-policy", opt =>
    {
        opt.Window = TimeSpan.FromMinutes(1);
        opt.PermitLimit = int.TryParse(builder.Configuration["RateLimiting:SendPerMinute"], out var sendLimit) ? sendLimit : 120;
        opt.QueueLimit = 0;
    });
});

builder.Services.AddProblemDetails();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Server=localhost;Database=SmtpEngineDb;Trusted_Connection=True;TrustServerCertificate=True;";
var masterKey = builder.Configuration["Encryption:MasterKey"];

builder.Services.AddSmtpEngine(
    options => options.UseSqlServer(connectionString),
    masterEncryptionKey: masterKey);

builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    return new JwtOptions
    {
        SigningKey = config["Jwt:Key"]
            ?? Environment.GetEnvironmentVariable("JWT_SIGNING_KEY")
            ?? string.Empty,
        Issuer = config["Jwt:Issuer"] ?? "SmtpEngine",
        Audience = config["Jwt:Audience"] ?? "SmtpEngine.Clients",
        AccessTokenMinutes = int.TryParse(config["Jwt:AccessTokenMinutes"], out var mins) ? mins : 15,
        RefreshTokenDays = int.TryParse(config["Jwt:RefreshTokenDays"], out var days) ? days : 7
    };
});
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<PasswordHashingService>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
builder.Services.AddOptions<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<JwtOptions>((options, jwtOptions) =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey))
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "SmtpEngine API",
        Version = "v1"
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT access token (from /api/auth/login or /api/auth/register)."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// Fail closed on startup if JWT signing key is missing or too short
app.Services.GetRequiredService<JwtTokenService>();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SmtpEngineDbContext>();
    if (db.Database.IsRelational())
    {
        await db.Database.MigrateAsync();
    }
    else
    {
        await db.Database.EnsureCreatedAsync();
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
}
else
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "SmtpEngine API v1");
    });
}

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.Run();

public partial class Program { }
