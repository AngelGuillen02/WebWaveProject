using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SistemaVisionTech.Features.Acceso.Dtos.Auth;
using SistemaVisionTech.Features.Acceso.Interfaces;
using SistemaVisionTech.Features.Acceso.Services;
using SistemaVisionTech.Features.Auditoria.Interfaces;
using SistemaVisionTech.Features.Auditoria.Services;
using SistemaVisionTech.Infrastructure;
using Xunit;

namespace SistemaVisionTech.Tests
{
    public class LiveLoginTests
    {
        [Fact]
        public async Task TestDirectLoginAgainstDatabase()
        {
            var services = new ServiceCollection();

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    { "Jwt:Key", "S1st3m4V1s10nT3ch_S3cr3tK3y_#2026!_MustBe32Chars+" },
                    { "Jwt:Issuer", "SistemaVisionTech.API" },
                    { "Jwt:Audience", "SistemaVisionTech.Client" }
                })
                .Build();

            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging(b => b.AddConsole());
            services.AddHttpContextAccessor();

            string connStr = "Host=aws-1-ca-central-1.pooler.supabase.com;Port=5432;Database=postgres;Username=postgres.apiikgdljrnwbtpyojig;Password=Clave#3Base.Sistema.Facturacion;SSL Mode=Require;Trust Server Certificate=true;Pooling=true;";

            services.AddDbContext<WebWaveDbContext>(options =>
            {
                options.UseNpgsql(connStr);
            });

            services.AddScoped<IJwtTokenService, JwtTokenService>();
            services.AddScoped<IAuditoriaService, AuditoriaService>();
            services.AddScoped<IAuthService, AuthService>();

            var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();

            var result = await authService.LoginAsync(new LoginRequestDto
            {
                Email = "admin@visiontech.com",
                Contraseña = "Admin123!"
            });

            Assert.True(result.Success, result.Error ?? "Error desconocido en login");
            Assert.NotNull(result.Data);
            Assert.NotEmpty(result.Data.Token);
        }

        [Fact]
        public async Task MigrateSupabaseAddTipoISV()
        {
            string connStr = "Host=aws-1-ca-central-1.pooler.supabase.com;Port=5432;Database=postgres;Username=postgres.apiikgdljrnwbtpyojig;Password=Clave#3Base.Sistema.Facturacion;SSL Mode=Require;Trust Server Certificate=true;Pooling=true;";
            using var conn = new Npgsql.NpgsqlConnection(connStr);
            await conn.OpenAsync();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_name = 'VentasDetalles' AND table_schema = 'public') THEN
                        EXECUTE 'ALTER TABLE public.""VentasDetalles"" ADD COLUMN IF NOT EXISTS ""TipoISV"" VARCHAR(10) NOT NULL DEFAULT ''ISV15''';
                    END IF;
                    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'dbo' AND table_name = 'VentasDetalles') THEN
                        EXECUTE 'ALTER TABLE dbo.""VentasDetalles"" ADD COLUMN IF NOT EXISTS ""TipoISV"" VARCHAR(10) NOT NULL DEFAULT ''ISV15''';
                    END IF;
                END $$;
            ";
            await cmd.ExecuteNonQueryAsync();
            Console.WriteLine("[MIGRACION SUPABASE] Columna TipoISV asegurada con éxito!");
        }

        [Fact]
        public async Task TestQueryVentasAgainstSupabase()
        {
            var services = new ServiceCollection();
            string connStr = "Host=aws-1-ca-central-1.pooler.supabase.com;Port=5432;Database=postgres;Username=postgres.apiikgdljrnwbtpyojig;Password=Clave#3Base.Sistema.Facturacion;SSL Mode=Require;Trust Server Certificate=true;Pooling=true;";

            services.AddDbContext<WebWaveDbContext>(options =>
            {
                options.UseNpgsql(connStr);
            });

            var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<WebWaveDbContext>();

            try
            {
                var query = context.Ventas
                    .AsNoTracking()
                    .Include(v => v.Cliente)
                    .Include(v => v.EstadoVenta)
                    .Include(v => v.Detalles)
                        .ThenInclude(d => d.Producto)
                    .Include(v => v.Pagos)
                        .ThenInclude(p => p.MetodoPago)
                    .OrderByDescending(v => v.FechaVenta);

                var ventas = await query.Take(10).ToListAsync();
                Console.WriteLine($"[VENTAS] Encontradas {ventas.Count} ventas en Supabase!");
                foreach (var v in ventas)
                {
                    Console.WriteLine($"  Venta #{v.VentaId}, Total: {v.Total}, EsCot: {v.EsCotizacion}, NumCot: {v.NumeroCotizacion}, Detalles: {v.Detalles?.Count}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR FATAL VENTAS]: {ex.GetType().Name} -> {ex.Message}");
                if (ex.InnerException != null)
                {
                    Console.WriteLine($"[INNER EXCEPTION]: {ex.InnerException.GetType().Name} -> {ex.InnerException.Message}");
                }
                throw;
            }
        }
    }
}
