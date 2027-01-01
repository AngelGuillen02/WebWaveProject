using Microsoft.EntityFrameworkCore;
using SistemaVisionTech.Common;
using SistemaVisionTech.Features.Inventario.Enums;
using SistemaVisionTech.Features.SAR.Interfaces;
using SistemaVisionTech.Features.Ventas.Dtos;
using SistemaVisionTech.Features.Ventas.Enums;
using SistemaVisionTech.Features.Ventas.Interfaces;
using SistemaVisionTech.Infrastructure;
using SistemaVisionTech.Infrastructure.Entities;
using System.Text;

namespace SistemaVisionTech.Features.Ventas.Services
{
    public class VentasService : IVentasService
    {
        private readonly WebWaveDbContext _context;
        private readonly ISARService _sarService;

        public VentasService(WebWaveDbContext context, ISARService sarService)
        {
            _context = context;
            _sarService = sarService;
        }

        public async Task<Result<IEnumerable<VentasDto>>> ObtenerVentasAsync(int? page = null, int? pageSize = null)
        {
            var query = _context.Ventas
                .AsNoTracking()
                .Include(v => v.Cliente)
                .Include(v => v.EstadoVenta)
                .Include(v => v.Detalles)
                    .ThenInclude(d => d.Producto)
                .Include(v => v.Pagos)
                    .ThenInclude(p => p.MetodoPago)
                .OrderByDescending(v => v.FechaVenta);

            List<Venta> ventas;
            if (page.HasValue && pageSize.HasValue && page.Value > 0 && pageSize.Value > 0)
            {
                ventas = await query.Skip((page.Value - 1) * pageSize.Value).Take(pageSize.Value).ToListAsync();
            }
            else
            {
                ventas = await query.Take(300).ToListAsync();
            }

            List<int> ventaIds = ventas.Select(v => v.VentaId).ToList();

            List<FacturasEmitidas> facturas = await _context.FacturasEmitidas
                .AsNoTracking()
                .Where(f => ventaIds.Contains(f.VentaId))
                .ToListAsync();

            Dictionary<int, FacturasEmitidas> facturasDict = facturas
                .GroupBy(f => f.VentaId)
                .ToDictionary(g => g.Key, g => g.First());

            IEnumerable<VentasDto> dtos = ventas.Select(v =>
                MapearVentaResponse(v, facturasDict.GetValueOrDefault(v.VentaId)));

            return Result<IEnumerable<VentasDto>>.Ok(dtos);
        }

        public async Task<Result<VentasDto>> ObtenerVentaPorIdAsync(int ventaId)
        {
            Venta? venta = await _context.Ventas
                .AsNoTracking()
                .Include(v => v.Cliente)
                .Include(v => v.EstadoVenta)
                .Include(v => v.Detalles)
                    .ThenInclude(d => d.Producto)
                .Include(v => v.Pagos)
                    .ThenInclude(p => p.MetodoPago)
                .FirstOrDefaultAsync(v => v.VentaId == ventaId);

            if (venta is null)
                return Result<VentasDto>.Fail($"El documento con Id {ventaId} no fue encontrado.");

            FacturasEmitidas? factura = await _context.FacturasEmitidas
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.VentaId == ventaId);

            return Result<VentasDto>.Ok(MapearVentaResponse(venta, factura));
        }

        public async Task<Result<VentasDto>> CrearVentaAsync(CrearVentaDto dto)
        {
            if (dto.Detalles is null || !dto.Detalles.Any())
                return Result<VentasDto>.Fail("El documento debe tener al menos un producto.", isValidation: true);

            if (dto.Detalles.Any(d => d.Cantidad <= 0))
                return Result<VentasDto>.Fail("La cantidad de cada producto debe ser mayor a cero.", isValidation: true);

            if (dto.Detalles.GroupBy(d => d.ProductoId).Any(g => g.Count() > 1))
                return Result<VentasDto>.Fail("No se puede repetir el mismo producto en los renglones de detalle.", isValidation: true);

            Cliente? cliente = null;
            if (dto.ClienteId > 0)
            {
                cliente = await _context.Clientes
                    .FirstOrDefaultAsync(c => c.ClienteId == dto.ClienteId);
            }

            if (cliente is null)
            {
                cliente = await _context.Clientes
                    .FirstOrDefaultAsync(c => c.Nombre == "Consumidor Final" || c.RTN == "0000-0000-00000" || c.RTN == "00000000000000");

                if (cliente is null)
                {
                    cliente = new Cliente
                    {
                        Nombre = "Consumidor Final",
                        RTN = "0000-0000-00000",
                        Email = "consumidorfinal@visiontech.hn",
                        Telefono = "0000-0000",
                        Direccion = "Honduras",
                        Activo = true
                    };
                    _context.Clientes.Add(cliente);
                    await _context.SaveChangesAsync();
                }

                dto.ClienteId = cliente.ClienteId;
            }

            List<int> productosIds = dto.Detalles.Select(d => d.ProductoId).ToList();

            List<Producto> productos = await _context.Productos
                .Where(p => productosIds.Contains(p.ProductoId))
                .ToListAsync();

            List<int> productosNoEncontrados = productosIds
                .Except(productos.Select(p => p.ProductoId))
                .ToList();

            if (productosNoEncontrados.Any())
                return Result<VentasDto>.Fail($"Los siguientes productos no existen: {string.Join(", ", productosNoEncontrados)}.");

            List<VentasDetalles> detallesEntidad = [];
            foreach (var detalle in dto.Detalles)
            {
                Producto producto = productos.First(p => p.ProductoId == detalle.ProductoId);

                // Integridad financiera: En facturas fiscales SAR oficiales el precio se toma obligatoriamente del catálogo del servidor.
                // En cotizaciones proforma se permite precio unitario personalizado siempre que sea mayor a cero.
                decimal precioUnitario = dto.EsCotizacion && detalle.PrecioUnitario > 0
                    ? detalle.PrecioUnitario
                    : producto.Precio;

                decimal subtotal = precioUnitario * detalle.Cantidad;

                // Validación estricta de descuento: No negativo, no mayor al subtotal de la línea, y con tope máximo del 25% por renglón
                decimal descuentoSolicitado = Math.Max(0, detalle.Descuento);
                decimal descuentoMaximo = Math.Round(subtotal * 0.25m, 2);
                decimal descuento = Math.Min(descuentoSolicitado, descuentoMaximo);
                decimal totalLinea = Math.Max(0, subtotal - descuento);

                string tipoISV = !string.IsNullOrWhiteSpace(detalle.TipoISV)
                    ? (detalle.TipoISV.Trim().Equals("EXENTO", StringComparison.OrdinalIgnoreCase) || detalle.TipoISV.Trim().Equals("Exento", StringComparison.OrdinalIgnoreCase) ? "Exento" : (detalle.TipoISV.Trim().Equals("ISV18", StringComparison.OrdinalIgnoreCase) ? "ISV18" : "ISV15"))
                    : (!string.IsNullOrWhiteSpace(producto.TipoISV) ? producto.TipoISV : "ISV15");

                detallesEntidad.Add(new VentasDetalles
                {
                    ProductoId = detalle.ProductoId,
                    Cantidad = detalle.Cantidad,
                    Precio = precioUnitario,
                    Total = totalLinea,
                    TipoISV = tipoISV
                });
            }

            decimal exentoVenta = 0, grav15Venta = 0, grav18Venta = 0;
            foreach (var d in detallesEntidad)
            {
                if (d.TipoISV.Equals("Exento", StringComparison.OrdinalIgnoreCase))
                    exentoVenta += d.Total;
                else if (d.TipoISV.Equals("ISV18", StringComparison.OrdinalIgnoreCase))
                    grav18Venta += d.Total;
                else
                    grav15Venta += d.Total;
            }
            decimal isv15Calculado = Math.Round(grav15Venta * 0.15m, 2);
            decimal isv18Calculado = Math.Round(grav18Venta * 0.18m, 2);
            decimal totalVenta = exentoVenta + grav15Venta + grav18Venta + isv15Calculado + isv18Calculado;

            // ==========================================
            // FLUJO 1: COTIZACIÓN (PROFORMA / ESTIMADO)
            // ==========================================
            if (dto.EsCotizacion)
            {
                Venta cotizacion = new()
                {
                    ClienteId = dto.ClienteId,
                    FechaVenta = DateTime.UtcNow,
                    Total = totalVenta,
                    EstadoVentaId = (int)EstadoVentaEnum.Cotizacion,
                    EsCotizacion = true,
                    Rtn = cliente.RTN ?? string.Empty,
                    Detalles = detallesEntidad
                };

                using var transCot = await _context.Database.BeginTransactionAsync();
                try
                {
                    _context.Ventas.Add(cotizacion);
                    await _context.SaveChangesAsync();

                    // Asignar identificador correlativo de cotización COT-000001
                    cotizacion.NumeroCotizacion = $"COT-{cotizacion.VentaId:D6}";

                    // Registro inicial en bitácora de auditoría
                    _context.CotizacionesHistorial.Add(new CotizacionesHistorial
                    {
                        VentaId = cotizacion.VentaId,
                        NumeroCotizacion = cotizacion.NumeroCotizacion,
                        Usuario = !string.IsNullOrWhiteSpace(dto.UsuarioNombre) ? dto.UsuarioNombre : "Usuario",
                        FechaModificacion = DateTime.UtcNow,
                        Accion = "CREACIÓN",
                        DetalleCambios = $"Creación inicial de cotización con {detallesEntidad.Count} ítem(s). Total: L. {totalVenta:N2}",
                        TotalAnterior = null,
                        TotalNuevo = totalVenta,
                        Motivo = "Creación de cotización",
                        Activo = true
                    });

                    await _context.SaveChangesAsync();
                    await transCot.CommitAsync();

                    return await ObtenerVentaPorIdAsync(cotizacion.VentaId);
                }
                catch (Exception ex)
                {
                    await transCot.RollbackAsync();
                    return Result<VentasDto>.Fail($"Error al generar la cotización: {ex.Message}");
                }
            }

            // ==========================================
            // FLUJO 2: FACTURA FISCAL SAR
            // ==========================================
            List<Inventarios> inventarios = await _context.Inventario
                .Where(i => productosIds.Contains(i.ProductoId))
                .ToListAsync();

            foreach (var detalle in dto.Detalles)
            {
                Inventarios? inv = inventarios.FirstOrDefault(i => i.ProductoId == detalle.ProductoId);
                int disponible = inv?.Cantidad ?? 0;

                if (inv is null || disponible < detalle.Cantidad)
                {
                    string nombreProd = productos.First(p => p.ProductoId == detalle.ProductoId).Nombre;
                    return Result<VentasDto>.Fail($"Stock insuficiente para '{nombreProd}'. Disponible: {disponible}, Solicitado: {detalle.Cantidad}.");
                }
            }

            Venta venta = new()
            {
                ClienteId = dto.ClienteId,
                FechaVenta = DateTime.UtcNow,
                Total = totalVenta,
                EstadoVentaId = dto.ConcretarVenta ? (int)EstadoVentaEnum.Confirmada : (int)EstadoVentaEnum.Pendiente,
                EsCotizacion = false,
                Rtn = cliente.RTN ?? string.Empty,
                Detalles = detallesEntidad
            };

            if (dto.ConcretarVenta)
            {
                int metodoId = dto.MetodoPagoId ?? 1;
                venta.Pagos.Add(new PagosVenta
                {
                    MetodoPagoId = metodoId,
                    Monto = totalVenta,
                    FechaPago = DateTime.UtcNow
                });
            }

            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                _context.Ventas.Add(venta);
                await _context.SaveChangesAsync(); // Asigna venta.VentaId en la base de datos

                foreach (var detalle in dto.Detalles)
                {
                    Inventarios inv = inventarios.First(i => i.ProductoId == detalle.ProductoId);
                    inv.Cantidad -= detalle.Cantidad;

                    _context.HistorialMovimientoInventario.Add(new HistorialMovimientoInventario
                    {
                        InventarioId = inv.InventarioId,
                        Cantidad = detalle.Cantidad,
                        TipoMovimiento = TipoMovimientoEnum.SALIDA.ToString(),
                        FechaMovimiento = DateTime.UtcNow,
                        OrigenTipo = "Venta",
                        OrigenId = venta.VentaId,
                        Usuario = !string.IsNullOrWhiteSpace(dto.UsuarioNombre) ? dto.UsuarioNombre : "Usuario"
                    });
                }

                _context.CotizacionesHistorial.Add(new CotizacionesHistorial
                {
                    VentaId = venta.VentaId,
                    NumeroCotizacion = null,
                    Usuario = !string.IsNullOrWhiteSpace(dto.UsuarioNombre) ? dto.UsuarioNombre : "Usuario",
                    FechaModificacion = DateTime.UtcNow,
                    Accion = "EMISIÓN FACTURA",
                    DetalleCambios = $"Emisión de Factura Fiscal con {dto.Detalles.Count} ítem(s). Cliente: {cliente.Nombre} (RTN: {cliente.RTN ?? "Consumidor Final"}). Total: L. {totalVenta:N2}.",
                    TotalAnterior = null,
                    TotalNuevo = totalVenta,
                    Motivo = "Facturación y venta formal",
                    Activo = true
                });

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                var innerMsg = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                return Result<VentasDto>.Fail($"Error al registrar la factura fiscal: {innerMsg}");
            }

            // Si se solicitó concretar y facturar con CAI del SAR
            if (dto.ConcretarVenta && dto.EmitirFactura)
            {
                try
                {
                    await _sarService.EmitirFacturaAsync(venta.VentaId, dto.SucursalId, dto.UsuarioNombre);
                }
                catch (Exception)
                {
                    // La venta quedó registrada, pero se alerta que el CAI debe revisarse
                }
            }

            return await ObtenerVentaPorIdAsync(venta.VentaId);
        }

        public async Task<Result<VentasDto>> ActualizarCotizacionAsync(int ventaId, ActualizarCotizacionDto dto, string usuarioNombre)
        {
            Venta? venta = await _context.Ventas
                .Include(v => v.Cliente)
                .Include(v => v.Pagos)
                .Include(v => v.Detalles)
                    .ThenInclude(d => d.Producto)
                .FirstOrDefaultAsync(v => v.VentaId == ventaId);

            if (venta is null)
                return Result<VentasDto>.Fail($"El documento con Id {ventaId} no existe.");

            if (venta.EstadoVentaId == (int)EstadoVentaEnum.Anulada)
            {
                return Result<VentasDto>.Fail("No es posible modificar un documento que ha sido anulado.", isValidation: true);
            }

            if (!venta.EsCotizacion)
            {
                return Result<VentasDto>.Fail("Por normativa fiscal del SAR, una factura fiscal emitida con CAI no puede ser modificada; únicamente puede anularse.", isValidation: true);
            }

            if (dto.Detalles is null || !dto.Detalles.Any())
                return Result<VentasDto>.Fail("El documento debe tener al menos un producto.", isValidation: true);

            if (dto.Detalles.Any(d => d.Cantidad <= 0))
                return Result<VentasDto>.Fail("La cantidad de cada producto debe ser mayor a cero.", isValidation: true);

            if (dto.Detalles.GroupBy(d => d.ProductoId).Any(g => g.Count() > 1))
                return Result<VentasDto>.Fail("No se puede repetir el mismo producto en los renglones del documento.", isValidation: true);

            Cliente? nuevoCliente = await _context.Clientes.FirstOrDefaultAsync(c => c.ClienteId == dto.ClienteId);
            if (nuevoCliente is null)
                return Result<VentasDto>.Fail($"El cliente con Id {dto.ClienteId} no existe.");

            List<int> productosIds = dto.Detalles.Select(d => d.ProductoId).ToList();
            List<Producto> productos = await _context.Productos
                .Where(p => productosIds.Contains(p.ProductoId))
                .ToListAsync();

            List<int> noEncontrados = productosIds.Except(productos.Select(p => p.ProductoId)).ToList();
            if (noEncontrados.Any())
                return Result<VentasDto>.Fail($"Los siguientes productos no existen: {string.Join(", ", noEncontrados)}.");

            decimal totalAnterior = venta.Total;
            string clienteAnterior = venta.Cliente?.Nombre ?? $"Cliente #{venta.ClienteId}";

            // Construir desglose detallado de modificaciones para auditoría
            StringBuilder cambiosSb = new();
            if (venta.ClienteId != dto.ClienteId)
            {
                cambiosSb.AppendLine($"Cliente cambiado: '{clienteAnterior}' → '{nuevoCliente.Nombre}'.");
            }

            // Comparar detalles anteriores vs nuevos
            Dictionary<int, VentasDetalles> viejosDetallesDict = venta.Detalles.ToDictionary(d => d.ProductoId, d => d);
            Dictionary<int, CrearVentaDetalleDto> nuevosDetallesDict = dto.Detalles.ToDictionary(d => d.ProductoId, d => d);

            foreach (var kvp in nuevosDetallesDict)
            {
                Producto prod = productos.First(p => p.ProductoId == kvp.Key);
                if (!viejosDetallesDict.TryGetValue(kvp.Key, out VentasDetalles? viejo))
                {
                    cambiosSb.AppendLine($"Producto agregado: '{prod.Nombre}' (Cant: {kvp.Value.Cantidad}, Precio: L. {kvp.Value.PrecioUnitario:N2}).");
                }
                else
                {
                    if (viejo.Cantidad != kvp.Value.Cantidad || viejo.Precio != kvp.Value.PrecioUnitario)
                    {
                        cambiosSb.AppendLine($"Producto '{prod.Nombre}' modificado: Cantidad {viejo.Cantidad} → {kvp.Value.Cantidad}, Precio L. {viejo.Precio:N2} → L. {kvp.Value.PrecioUnitario:N2}.");
                    }
                }
            }

            foreach (var kvp in viejosDetallesDict)
            {
                if (!nuevosDetallesDict.ContainsKey(kvp.Key))
                {
                    string nom = kvp.Value.Producto?.Nombre ?? $"Producto #{kvp.Key}";
                    cambiosSb.AppendLine($"Producto eliminado: '{nom}' (era Cant: {kvp.Value.Cantidad}).");
                }
            }

            // Preparar nuevos detalles
            List<VentasDetalles> nuevosDetalles = [];
            foreach (var det in dto.Detalles)
            {
                Producto prod = productos.First(p => p.ProductoId == det.ProductoId);
                decimal pu = det.PrecioUnitario > 0 ? det.PrecioUnitario : prod.Precio;
                decimal subtotal = pu * det.Cantidad;
                decimal totLinea = Math.Max(0, subtotal - det.Descuento);

                string tipoISV = !string.IsNullOrWhiteSpace(det.TipoISV)
                    ? (det.TipoISV.Trim().Equals("EXENTO", StringComparison.OrdinalIgnoreCase) || det.TipoISV.Trim().Equals("Exento", StringComparison.OrdinalIgnoreCase) ? "Exento" : (det.TipoISV.Trim().Equals("ISV18", StringComparison.OrdinalIgnoreCase) ? "ISV18" : "ISV15"))
                    : (!string.IsNullOrWhiteSpace(prod.TipoISV) ? prod.TipoISV : "ISV15");

                nuevosDetalles.Add(new VentasDetalles
                {
                    VentaId = ventaId,
                    ProductoId = det.ProductoId,
                    Cantidad = det.Cantidad,
                    Precio = pu,
                    Total = totLinea,
                    TipoISV = tipoISV
                });
            }

            decimal exentoNuevo = 0, grav15Nuevo = 0, grav18Nuevo = 0;
            foreach (var d in nuevosDetalles)
            {
                if (d.TipoISV.Equals("Exento", StringComparison.OrdinalIgnoreCase))
                    exentoNuevo += d.Total;
                else if (d.TipoISV.Equals("ISV18", StringComparison.OrdinalIgnoreCase))
                    grav18Nuevo += d.Total;
                else
                    grav15Nuevo += d.Total;
            }
            decimal isv15Nuevo = Math.Round(grav15Nuevo * 0.15m, 2);
            decimal isv18Nuevo = Math.Round(grav18Nuevo * 0.18m, 2);
            decimal nuevoTotal = exentoNuevo + grav15Nuevo + grav18Nuevo + isv15Nuevo + isv18Nuevo;

            if (totalAnterior != nuevoTotal)
            {
                cambiosSb.AppendLine($"Total ajustado: L. {totalAnterior:N2} → L. {nuevoTotal:N2}.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // Si es una factura formal emitida (no cotización), sincronizar existencias de inventario
                if (!venta.EsCotizacion)
                {
                    // 1. Revertir inventario de ítems anteriores
                    foreach (var viejo in venta.Detalles)
                    {
                        Inventarios? inv = await _context.Inventario.FirstOrDefaultAsync(i => i.ProductoId == viejo.ProductoId);
                        if (inv != null)
                        {
                            inv.Cantidad += viejo.Cantidad;
                            _context.HistorialMovimientoInventario.Add(new HistorialMovimientoInventario
                            {
                                InventarioId = inv.InventarioId,
                                Cantidad = viejo.Cantidad,
                                TipoMovimiento = TipoMovimientoEnum.ENTRADA.ToString(),
                                FechaMovimiento = DateTime.UtcNow,
                                OrigenTipo = "AjusteEdicionFactura"
                            });
                        }
                    }

                    // 2. Validar stock suficiente para los nuevos ítems
                    foreach (var nuevo in nuevosDetalles)
                    {
                        Inventarios? inv = await _context.Inventario.FirstOrDefaultAsync(i => i.ProductoId == nuevo.ProductoId);
                        int disponible = inv?.Cantidad ?? 0;
                        if (inv == null || disponible < nuevo.Cantidad)
                        {
                            await transaction.RollbackAsync();
                            Producto prod = productos.First(p => p.ProductoId == nuevo.ProductoId);
                            return Result<VentasDto>.Fail($"Stock insuficiente para '{prod.Nombre}'. Disponible: {disponible}, Requerido: {nuevo.Cantidad}.", isValidation: true);
                        }
                    }

                    // 3. Descontar nuevo inventario
                    foreach (var nuevo in nuevosDetalles)
                    {
                        Inventarios inv = await _context.Inventario.FirstAsync(i => i.ProductoId == nuevo.ProductoId);
                        inv.Cantidad -= nuevo.Cantidad;
                        _context.HistorialMovimientoInventario.Add(new HistorialMovimientoInventario
                        {
                            InventarioId = inv.InventarioId,
                            Cantidad = nuevo.Cantidad,
                            TipoMovimiento = TipoMovimientoEnum.SALIDA.ToString(),
                            FechaMovimiento = DateTime.UtcNow,
                            OrigenTipo = "AjusteEdicionFactura"
                        });
                    }

                    // 4. Actualizar factura fiscal emitida asociada si existe
                    FacturasEmitidas? factura = await _context.FacturasEmitidas.FirstOrDefaultAsync(f => f.VentaId == ventaId);
                    if (factura != null)
                    {
                        factura.Total = nuevoTotal;
                        factura.NombreCliente = nuevoCliente.Nombre;
                        factura.RTNCliente = nuevoCliente.RTN ?? string.Empty;

                        decimal exento = 0, grav15 = 0, grav18 = 0;
                        foreach (var det in nuevosDetalles)
                        {
                            Producto prod = productos.First(p => p.ProductoId == det.ProductoId);
                            string tipo = prod.TipoISV ?? "ISV15";
                            switch (tipo)
                            {
                                case "Exento":
                                    exento += det.Total;
                                    break;
                                case "ISV18":
                                    grav18 += det.Total;
                                    break;
                                default:
                                    grav15 += det.Total;
                                    break;
                            }
                        }
                        factura.MontoExento = exento;
                        factura.MontoGravado15 = grav15;
                        factura.MontoGravado18 = grav18;
                        factura.ISV15 = Math.Round(grav15 * 0.15m, 2);
                        factura.ISV18 = Math.Round(grav18 * 0.18m, 2);
                    }

                    // 5. Sincronizar pago si la venta tenía registros de pago
                    if (venta.Pagos.Any())
                    {
                        var primerPago = venta.Pagos.First();
                        primerPago.Monto = nuevoTotal;
                    }
                }

                // Reemplazar detalles de la venta
                _context.VentasDetalles.RemoveRange(venta.Detalles);
                venta.ClienteId = dto.ClienteId;
                if (venta.EsCotizacion)
                    venta.FechaVenta = DateTime.UtcNow;
                venta.Total = nuevoTotal;
                venta.Rtn = nuevoCliente.RTN ?? string.Empty;
                venta.Detalles = nuevosDetalles;

                string resumenCambios = cambiosSb.ToString().Trim();
                if (string.IsNullOrWhiteSpace(resumenCambios))
                {
                    resumenCambios = "Se actualizaron datos generales del documento sin cambios de monto.";
                }

                string docRef = !venta.EsCotizacion 
                    ? (await _context.FacturasEmitidas.Where(f => f.VentaId == ventaId).Select(f => f.NumeroFactura).FirstOrDefaultAsync() ?? $"VENTA-#{ventaId}")
                    : (venta.NumeroCotizacion ?? $"COT-{ventaId:D6}");

                string accion = !venta.EsCotizacion ? "EDICIÓN FACTURA" : "MODIFICACIÓN";

                // Registrar en bitácora de auditoría
                _context.CotizacionesHistorial.Add(new CotizacionesHistorial
                {
                    VentaId = ventaId,
                    NumeroCotizacion = docRef,
                    Usuario = !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre : "Administrador",
                    FechaModificacion = DateTime.UtcNow,
                    Accion = accion,
                    DetalleCambios = resumenCambios,
                    TotalAnterior = totalAnterior,
                    TotalNuevo = nuevoTotal,
                    Motivo = !string.IsNullOrWhiteSpace(dto.Motivo) ? dto.Motivo : "Edición autorizada por Administrador",
                    Activo = true
                });

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                var innerMsg = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                return Result<VentasDto>.Fail($"Error al actualizar el documento: {innerMsg}");
            }

            return await ObtenerVentaPorIdAsync(ventaId);
        }

        public async Task<Result<IEnumerable<CotizacionHistorialDto>>> ObtenerHistorialCotizacionAsync(int ventaId)
        {
            List<CotizacionHistorialDto> historial = await _context.CotizacionesHistorial
                .AsNoTracking()
                .Where(h => h.VentaId == ventaId && h.Activo)
                .OrderByDescending(h => h.FechaModificacion)
                .Select(h => new CotizacionHistorialDto
                {
                    Id = h.Id,
                    VentaId = h.VentaId,
                    NumeroCotizacion = h.NumeroCotizacion,
                    Usuario = h.Usuario,
                    FechaModificacion = h.FechaModificacion,
                    Accion = h.Accion,
                    DetalleCambios = h.DetalleCambios,
                    TotalAnterior = h.TotalAnterior,
                    TotalNuevo = h.TotalNuevo,
                    Motivo = h.Motivo
                })
                .ToListAsync();

            return Result<IEnumerable<CotizacionHistorialDto>>.Ok(historial);
        }

        public async Task<Result<VentasDto>> FacturarCotizacionAsync(int ventaId, int sucursalId, int metodoPagoId, string usuarioNombre)
        {
            Venta? venta = await _context.Ventas
                .Include(v => v.Detalles)
                    .ThenInclude(d => d.Producto)
                .Include(v => v.Pagos)
                .FirstOrDefaultAsync(v => v.VentaId == ventaId);

            if (venta is null)
                return Result<VentasDto>.Fail($"La cotización con Id {ventaId} no existe.");

            if (!venta.EsCotizacion || venta.EstadoVentaId != (int)EstadoVentaEnum.Cotizacion)
                return Result<VentasDto>.Fail("El documento no es una cotización pendiente o ya fue facturado.");

            List<int> productosIds = venta.Detalles.Select(d => d.ProductoId).ToList();
            List<Inventarios> inventarios = await _context.Inventario
                .Where(i => productosIds.Contains(i.ProductoId))
                .ToListAsync();

            // Validar stock antes de convertir la cotización a factura
            foreach (var detalle in venta.Detalles)
            {
                Inventarios? inv = inventarios.FirstOrDefault(i => i.ProductoId == detalle.ProductoId);
                int disponible = inv?.Cantidad ?? 0;

                if (inv is null || disponible < detalle.Cantidad)
                {
                    string nom = detalle.Producto?.Nombre ?? $"Producto #{detalle.ProductoId}";
                    return Result<VentasDto>.Fail($"Stock insuficiente para facturar '{nom}'. Disponible: {disponible}, Requerido: {detalle.Cantidad}.");
                }
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // Rebajar inventario y registrar Kardex
                foreach (var detalle in venta.Detalles)
                {
                    Inventarios inv = inventarios.First(i => i.ProductoId == detalle.ProductoId);
                    inv.Cantidad -= detalle.Cantidad;

                    _context.HistorialMovimientoInventario.Add(new HistorialMovimientoInventario
                    {
                        InventarioId = inv.InventarioId,
                        Cantidad = detalle.Cantidad,
                        TipoMovimiento = TipoMovimientoEnum.SALIDA.ToString(),
                        FechaMovimiento = DateTime.UtcNow,
                        OrigenTipo = "Venta",
                        OrigenId = ventaId,
                        Usuario = !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre : "Usuario"
                    });
                }

                // Registrar pago
                venta.Pagos.Add(new PagosVenta
                {
                    MetodoPagoId = metodoPagoId > 0 ? metodoPagoId : 1,
                    Monto = venta.Total,
                    FechaPago = DateTime.UtcNow
                });

                // Cambiar a venta formal confirmada
                venta.EsCotizacion = false;
                venta.FechaVenta = DateTime.UtcNow;
                venta.EstadoVentaId = (int)EstadoVentaEnum.Confirmada;

                // Bitácora de auditoría
                _context.CotizacionesHistorial.Add(new CotizacionesHistorial
                {
                    VentaId = ventaId,
                    NumeroCotizacion = venta.NumeroCotizacion,
                    Usuario = !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre : "Usuario",
                    FechaModificacion = DateTime.UtcNow,
                    Accion = "FACTURADA",
                    DetalleCambios = $"Cotización {venta.NumeroCotizacion} aprobada y convertida en Factura Fiscal SAR. Total: L. {venta.Total:N2}.",
                    TotalAnterior = venta.Total,
                    TotalNuevo = venta.Total,
                    Motivo = "Aprobación y emisión de factura fiscal",
                    Activo = true
                });

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                string detalleError = ex.InnerException != null ? $"{ex.Message} -> {ex.InnerException.Message}" : ex.Message;
                return Result<VentasDto>.Fail($"Error al facturar la cotización: {detalleError}");
            }

            try
            {
                // Emitir factura SAR oficial con CAI
                await _sarService.EmitirFacturaAsync(ventaId, sucursalId, usuarioNombre);
            }
            catch (Exception)
            {
                // Factura registrada en base
            }

            return await ObtenerVentaPorIdAsync(ventaId);
        }

        public async Task<Result<VentasDto>> ConfirmarVentaAsync(int ventaId)
        {
            Venta? venta = await _context.Ventas
                .FirstOrDefaultAsync(v => v.VentaId == ventaId);

            if (venta is null)
                return Result<VentasDto>.Fail($"La venta con Id {ventaId} no existe.");

            if (venta.EstadoVentaId != (int)EstadoVentaEnum.Pendiente)
                return Result<VentasDto>.Fail("Solo se pueden confirmar ventas en estado Pendiente.");

            venta.EstadoVentaId = (int)EstadoVentaEnum.Confirmada;
            await _context.SaveChangesAsync();

            // Emitir factura automáticamente al confirmar si no la tiene
            await _sarService.EmitirFacturaAsync(ventaId, 1);

            return await ObtenerVentaPorIdAsync(ventaId);
        }

        public async Task<Result<VentasDto>> AnularVentaAsync(int ventaId, string? usuarioNombre = null)
        {
            string usuarioLog = string.IsNullOrWhiteSpace(usuarioNombre) ? "Administrador" : usuarioNombre.Trim();

            Venta? venta = await _context.Ventas
                .Include(v => v.Detalles)
                .FirstOrDefaultAsync(v => v.VentaId == ventaId);

            if (venta is null)
                return Result<VentasDto>.Fail($"El documento con Id {ventaId} no existe.");

            if (venta.EstadoVentaId == (int)EstadoVentaEnum.Anulada)
                return Result<VentasDto>.Fail("El documento ya se encuentra anulado.");

            // Si es cotización, simplemente se marca como anulada (no afectó inventario)
            if (venta.EsCotizacion)
            {
                venta.EstadoVentaId = (int)EstadoVentaEnum.Anulada;
                _context.CotizacionesHistorial.Add(new CotizacionesHistorial
                {
                    VentaId = ventaId,
                    NumeroCotizacion = venta.NumeroCotizacion,
                    Usuario = usuarioLog,
                    FechaModificacion = DateTime.UtcNow,
                    Accion = "ANULADA",
                    DetalleCambios = "Cotización anulada/cancelada.",
                    TotalAnterior = venta.Total,
                    TotalNuevo = 0,
                    Motivo = "Cancelación de cotización",
                    Activo = true
                });

                await _context.SaveChangesAsync();
                return await ObtenerVentaPorIdAsync(ventaId);
            }

            // Para facturas formales, reponer inventario
            List<int> productosIds = venta.Detalles.Select(d => d.ProductoId).ToList();

            List<Inventarios> inventarios = await _context.Inventario
                .Where(i => productosIds.Contains(i.ProductoId))
                .ToListAsync();

            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                foreach (var detalle in venta.Detalles)
                {
                    Inventarios? inv = inventarios.FirstOrDefault(i => i.ProductoId == detalle.ProductoId);
                    if (inv != null)
                    {
                        inv.Cantidad += detalle.Cantidad;

                        _context.HistorialMovimientoInventario.Add(new HistorialMovimientoInventario
                        {
                            InventarioId = inv.InventarioId,
                            Cantidad = detalle.Cantidad,
                            TipoMovimiento = TipoMovimientoEnum.ENTRADA.ToString(),
                            FechaMovimiento = DateTime.UtcNow,
                            OrigenTipo = "AnulacionVenta",
                            OrigenId = ventaId,
                            Usuario = usuarioLog
                        });
                    }
                }

                venta.EstadoVentaId = (int)EstadoVentaEnum.Anulada;

                // Anular factura si fue emitida
                FacturasEmitidas? factura = await _context.FacturasEmitidas
                    .FirstOrDefaultAsync(f => f.VentaId == ventaId);
                if (factura != null)
                {
                    factura.Activo = false;
                }

                _context.CotizacionesHistorial.Add(new CotizacionesHistorial
                {
                    VentaId = ventaId,
                    NumeroCotizacion = factura?.NumeroFactura ?? $"Venta #{ventaId}",
                    Usuario = usuarioLog,
                    FechaModificacion = DateTime.UtcNow,
                    Accion = "ANULACIÓN FACTURA",
                    DetalleCambios = $"Factura SAR anulada. Se restituyeron {venta.Detalles.Count} ítem(s) al stock de inventario. Total cancelado: L. {venta.Total:N2}.",
                    TotalAnterior = venta.Total,
                    TotalNuevo = 0,
                    Motivo = "Anulación fiscal de documento",
                    Activo = true
                });

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return await ObtenerVentaPorIdAsync(ventaId);
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return Result<VentasDto>.Fail($"Error al anular la venta: {ex.Message}");
            }
        }

        public async Task<Result<PagoVentaDto>> RegistrarPagoAsync(CrearPagoVentaDto dto)
        {
            if (dto.Monto <= 0)
                return Result<PagoVentaDto>.Fail("El monto del pago debe ser mayor a cero.", isValidation: true);

            Venta? venta = await _context.Ventas
                .Include(v => v.Pagos)
                .FirstOrDefaultAsync(v => v.VentaId == dto.VentaId);

            if (venta is null)
                return Result<PagoVentaDto>.Fail($"La venta con Id {dto.VentaId} no existe.");

            decimal totalPagado = venta.Pagos.Sum(p => p.Monto);
            decimal pendientePago = venta.Total - totalPagado;

            if (dto.Monto > pendientePago)
                return Result<PagoVentaDto>.Fail($"El monto excede el saldo pendiente. Pendiente: {pendientePago:C}, Monto enviado: {dto.Monto:C}.");

            MetodosPago? metodoPago = await _context.MetodosPago
                .FirstOrDefaultAsync(m => m.MetodoPagoId == dto.MetodoPagoId);

            if (metodoPago is null)
                return Result<PagoVentaDto>.Fail($"El método de pago con Id {dto.MetodoPagoId} no existe.");

            PagosVenta pago = new()
            {
                VentaId = dto.VentaId,
                MetodoPagoId = dto.MetodoPagoId,
                Monto = dto.Monto,
                FechaPago = DateTime.UtcNow
            };

            _context.PagosVenta.Add(pago);

            if (totalPagado + dto.Monto >= venta.Total)
            {
                venta.EstadoVentaId = (int)EstadoVentaEnum.Confirmada;
                // Emitir factura automáticamente
                await _sarService.EmitirFacturaAsync(venta.VentaId, 1);
            }

            await _context.SaveChangesAsync();

            return Result<PagoVentaDto>.Ok(new PagoVentaDto
            {
                PagoVentaId = pago.PagoVentaId,
                VentaId = pago.VentaId,
                MetodoPago = metodoPago.Nombre,
                Monto = pago.Monto,
                FechaPago = pago.FechaPago
            });
        }

        private static VentasDto MapearVentaResponse(Venta v, FacturasEmitidas? factura = null)
        {
            string estadoTexto;
            if (v.EstadoVentaId == (int)EstadoVentaEnum.Anulada || v.EstadoVentaId == 3 ||
                (v.EstadoVenta?.Nombre != null && (
                    v.EstadoVenta.Nombre.Equals("Cancelado", StringComparison.OrdinalIgnoreCase) ||
                    v.EstadoVenta.Nombre.Equals("Cancelada", StringComparison.OrdinalIgnoreCase) ||
                    v.EstadoVenta.Nombre.Equals("Anulada", StringComparison.OrdinalIgnoreCase) ||
                    v.EstadoVenta.Nombre.Equals("Anulado", StringComparison.OrdinalIgnoreCase)
                )))
            {
                estadoTexto = "Anulada";
            }
            else if (v.EsCotizacion)
            {
                estadoTexto = "Cotización";
            }
            else
            {
                estadoTexto = v.EstadoVenta?.Nombre ?? (v.EstadoVentaId == 2 ? "Confirmada" : "Pendiente");
            }

            decimal isv15Cot = 0, isv18Cot = 0, exentoCot = 0, grav15Cot = 0;
            if (v.EsCotizacion)
            {
                foreach (var d in v.Detalles)
                {
                    string tipo = !string.IsNullOrWhiteSpace(d.TipoISV)
                        ? d.TipoISV
                        : (d.Producto?.TipoISV ?? "ISV15");

                    if (tipo.Equals("Exento", StringComparison.OrdinalIgnoreCase))
                        exentoCot += d.Total;
                    else if (tipo.Equals("ISV18", StringComparison.OrdinalIgnoreCase))
                        isv18Cot += Math.Round(d.Total * 0.18m, 2);
                    else
                    {
                        grav15Cot += d.Total;
                        isv15Cot += Math.Round(d.Total * 0.15m, 2);
                    }
                }
            }

            return new VentasDto
            {
                VentaId = v.VentaId,
                ClienteId = v.ClienteId,
                Cliente = v.Cliente?.Nombre ?? "Cliente general",
                FechaVenta = v.FechaVenta,
                Total = factura?.Total ?? v.Total,
                EstadoVenta = estadoTexto,
                EsCotizacion = v.EsCotizacion,
                NumeroCotizacion = v.NumeroCotizacion,
                NumeroFactura = factura?.NumeroFactura,
                CAI = factura?.CAI,
                ISV15 = factura?.ISV15 ?? (v.EsCotizacion ? isv15Cot : null),
                ISV18 = factura?.ISV18 ?? (v.EsCotizacion ? isv18Cot : null),
                MontoExento = factura?.MontoExento ?? (v.EsCotizacion ? exentoCot : null),
                MontoGravado15 = factura?.MontoGravado15 ?? (v.EsCotizacion ? grav15Cot : null),
                FechaFactura = factura?.FechaEmision,
                Detalles = v.Detalles.Select(d => new VentaDetalleDto
                {
                    VentaDetalleId = d.VentaDetalleId,
                    ProductoId = d.ProductoId,
                    Producto = d.Producto?.Nombre ?? $"Producto #{d.ProductoId}",
                    Cantidad = d.Cantidad,
                    Precio = d.Precio,
                    Total = d.Total,
                    TipoISV = !string.IsNullOrWhiteSpace(d.TipoISV) ? d.TipoISV : (d.Producto?.TipoISV ?? "ISV15")
                }).ToList(),
                Pagos = v.Pagos.Select(p => new PagoVentaDto
                {
                    PagoVentaId = p.PagoVentaId,
                    VentaId = p.VentaId,
                    MetodoPago = p.MetodoPago?.Nombre ?? "Efectivo",
                    Monto = p.Monto,
                    FechaPago = p.FechaPago
                }).ToList()
            };
        }

        public async Task<Result> LimpiarTodasLasFacturasAsync(string usuarioActual)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // 1. Reponer inventario de las ventas eliminadas
                var ventasConDetalles = await _context.Ventas
                    .Include(v => v.Detalles)
                    .ToListAsync();

                foreach (var v in ventasConDetalles)
                {
                    if (v.Detalles != null)
                    {
                        foreach (var d in v.Detalles)
                        {
                            var inv = await _context.Inventario.FirstOrDefaultAsync(i => i.ProductoId == d.ProductoId);
                            if (inv != null)
                            {
                                inv.Cantidad += d.Cantidad;
                            }
                        }
                    }
                }

                // 2. Eliminar facturas emitidas SAR
                var facturas = await _context.FacturasEmitidas.ToListAsync();
                if (facturas.Count > 0)
                {
                    _context.FacturasEmitidas.RemoveRange(facturas);
                }

                // 3. Eliminar historial de cotizaciones, detalles, pagos y ventas
                var historiales = await _context.CotizacionesHistorial.ToListAsync();
                if (historiales.Count > 0)
                {
                    _context.CotizacionesHistorial.RemoveRange(historiales);
                }

                var detalles = await _context.VentasDetalles.ToListAsync();
                if (detalles.Count > 0)
                {
                    _context.VentasDetalles.RemoveRange(detalles);
                }

                var pagos = await _context.PagosVenta.ToListAsync();
                if (pagos.Count > 0)
                {
                    _context.PagosVenta.RemoveRange(pagos);
                }

                if (ventasConDetalles.Count > 0)
                {
                    _context.Ventas.RemoveRange(ventasConDetalles);
                }

                // 4. Resetear correlativo SAR al inicio (40 para que inicie en 41)
                var sar = await _context.ConfiguracionSAR.FirstOrDefaultAsync(s => s.SucursalId == 1 && s.Activo);
                if (sar != null)
                {
                    int inicio = 40;
                    var match = System.Text.RegularExpressions.Regex.Match(sar.RangoDesde, @"\d+$");
                    if (match.Success && int.TryParse(match.Value, out int rangoInicio))
                    {
                        inicio = Math.Max(0, rangoInicio - 1);
                    }
                    sar.CorrelativoActual = inicio;
                    _context.ConfiguracionSAR.Update(sar);
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                var auditEvent = new SistemaVisionTech.Infrastructure.Entities.Auditoria
                {
                    Tipo = "VENTA",
                    EntidadId = 0,
                    Referencia = "PURGA_FACTURAS",
                    Usuario = usuarioActual,
                    Fecha = DateTime.UtcNow,
                    Accion = "ELIMINACION",
                    Detalle = "Se eliminaron todas las facturas y ventas de prueba y se restableció el correlativo del SAR.",
                    ValorAnterior = ventasConDetalles.Count.ToString(),
                    ValorNuevo = "0",
                    Motivo = "Purga administrativa de facturas solicitada por el usuario",
                    Activo = true
                };
                _context.Auditoria.Add(auditEvent);
                await _context.SaveChangesAsync();

                return Result.Ok();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                Console.WriteLine($"Error al purgar facturas: {ex.Message}");
                return Result.Fail($"Error al limpiar facturas: {ex.Message}");
            }
        }
    }
}
