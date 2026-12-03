using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using LivreMente.Api.Models;
using LivreMente.Api.Models.Enums;
using LivreMente.Api.Endpoints;
using LivreMente.Api.Services;
using LivreMente.Api.Security;
using LivreMente.Api.Email;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// Hospedagem em container (Koyeb/Render/Cloud Run): escuta na porta injetada via PORT.
var containerPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(containerPort))
    builder.WebHost.UseUrls($"http://0.0.0.0:{containerPort}");

// Atrás do proxy TLS da plataforma: respeita X-Forwarded-Proto para o esquema https
// (evita loop de redirecionamento no UseHttpsRedirection e mantém os links corretos).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // Habilita o botão "Authorize" no Swagger para enviar o token JWT.
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Cole o token JWT obtido em POST /api/auth/login (apenas o token, sem o prefixo 'Bearer ').",
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" },
            },
            Array.Empty<string>()
        },
    });
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");

builder.Services.AddDbContext<LivreMenteDbContext>(opt =>
    opt.UseNpgsql(connectionString, o =>
    {
        o.MapEnum<Gender>("gender_enum");
        o.MapEnum<PublicationSource>("source_enum");
        o.MapEnum<PublicationType>("type_enum");
        o.MapEnum<ReadingStatus>("reading_status_enum");
        o.MapEnum<PreferenceType>("preference_type_enum");
    }));

// Camada de serviços (regra de negócio).
builder.Services.AddScoped<IGenreService, GenreService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPasswordHasher, BCryptPasswordHasher>();
builder.Services.AddScoped<IJwtTokenService, JwtTokenService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IPreferenceService, PreferenceService>();
builder.Services.AddScoped<IPublicationService, PublicationService>();
builder.Services.AddScoped<IReadingService, ReadingService>();
builder.Services.AddScoped<IReadingFileService, ReadingFileService>();
builder.Services.AddScoped<IShelfService, ShelfService>();
builder.Services.AddScoped<IDictionaryService, DictionaryService>();
builder.Services.AddScoped<IRecommendationService, RecommendationService>();
builder.Services.AddScoped<ISupportService, SupportService>(); // contato do Suporte (#84)
builder.Services.AddSingleton<IRecommendationIndex, RecommendationIndex>();
builder.Services.AddHostedService<RecommendationIndexBuilder>();
builder.Services.AddHttpClient(); // proxy dos arquivos de leitura (EPUB/PDF)
// Dicionário (RF07): fonte externa. BaseAddress configurável (Dictionary:BaseUrl).
builder.Services.AddHttpClient("dictionary", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Dictionary:BaseUrl"] ?? "https://api.dictionaryapi.dev/");
    c.Timeout = TimeSpan.FromSeconds(10);
});
// Fallback do dicionário (RF07): Wiktionary REST da Wikimedia, usada quando a
// fonte primária está indisponível. A Wikimedia pede um User-Agent identificável.
builder.Services.AddHttpClient("dictionary-fallback", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Dictionary:FallbackBaseUrl"] ?? "https://en.wiktionary.org/");
    c.Timeout = TimeSpan.FromSeconds(10);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("LivreMente/1.0 (https://github.com/amandapellin/livremente_backend)");
});
builder.Services.AddMemoryCache(o => o.SizeLimit = 256L * 1024 * 1024); // cache dos arquivos de leitura (bytes), limite ~256 MB
builder.Services.AddHostedService<PopularBooksCacheWarmer>(); // pré-aquece o cache dos livros populares no startup
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Provedor de e-mail selecionado por configuração: "Acs" (Azure Communication Services,
// real), "Smtp" (real) ou "Logging" (dev, padrão).
var emailProvider = builder.Configuration["Email:Provider"];
if (string.Equals(emailProvider, "Acs", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddScoped<IEmailSender, AcsEmailSender>();
else if (string.Equals(emailProvider, "Smtp", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
else
    builder.Services.AddScoped<IEmailSender, LoggingEmailSender>();

// Rate limit do contato do Suporte (#84): janela fixa por IP (anti-abuso).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("support-contact", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
            }));
});

// Autenticação JWT: valida assinatura, emissor, audiência e expiração dos tokens.
var jwtSection = builder.Configuration.GetSection("Jwt");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Não remapear claims (mantém `sub` como `sub`, lido em ClaimsPrincipalExtensions.GetUserId).
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSection["Issuer"],
            ValidAudience = jwtSection["Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtSection["Key"]
                    ?? throw new InvalidOperationException("Jwt:Key não configurado (User Secrets / variável de ambiente)."))),
        };
    });
builder.Services.AddAuthorization();

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseCors("FrontendPolicy");
// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapGenreEndpoints();
app.MapAuthEndpoints();
app.MapUserEndpoints();
app.MapPublicationEndpoints();
app.MapReadingEndpoints();
app.MapDictionaryEndpoints();
app.MapShelfEndpoints();
app.MapRecommendationEndpoints();
app.MapSupportEndpoints();

// Bootstrap do schema em banco novo (ex.: Neon): cria extensão, enums e tabelas a
// partir do modelo. Idempotente — não faz nada se o schema já existe. Pode ser
// desligado com DB_ENSURE_CREATED=false.
if (!string.Equals(Environment.GetEnvironmentVariable("DB_ENSURE_CREATED"), "false", StringComparison.OrdinalIgnoreCase))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<LivreMenteDbContext>();
    db.Database.EnsureCreated();
}

app.Run();

