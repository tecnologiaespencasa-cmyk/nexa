using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Nexa.Data;
using Nexa.Data.Entities;
using Nexa.Helpers;

namespace Nexa.Controllers;

/// <summary>
/// Informe de egresos de agudos y Programa crónicos: una fila por paciente dado de alta, con el
/// programa del que egresó, la fecha de ingreso y la de egreso.
///
/// Qué cuenta como egreso:
/// - Agudos: una atención con estado de alta («Aceptado alta», «Cronico alta», «Alta Estancia
///   Prolongada») y su fecha de alta. Las canceladas y rechazadas cierran la atención pero nunca se
///   prestaron: no son altas. Tampoco las copias internas de despacho a farmacia.
/// - Programa crónicos: una atención con fecha de egreso real (la 0001-01-01 de las cargas antiguas
///   no es un egreso, <see cref="CensoVisibility.HayEgreso"/>).
///
/// El rango es por fecha de egreso. Un alta sin fecha registrada no se puede ubicar en ningún rango:
/// va en la hoja "Sin fecha de egreso", con las que ingresaron en ese mismo rango, para que no se
/// pierda de vista.
///
/// Los datos del paciente salen del maestro (su ficha actual) y, si la atención no está vinculada a
/// él, de la propia atención. Lo de la atención (fechas, diagnóstico, alta) sale siempre del registro.
/// </summary>
public partial class CensoController
{
    private static readonly string[] EncabezadosEgresos =
    [
        "Fecha de egreso", "Programa del que egresó", "Fecha de ingreso", "Días de estancia",
        "Estado registrado", "Motivo de egreso", "Tipo de documento", "Documento", "Paciente", "Edad",
        "Género", "Teléfono", "Dirección", "Municipio", "Asegurador", "Código CIE10", "Diagnóstico",
        "Gestionó el alta"
    ];

    [HttpGet]
    public async Task<IActionResult> ExportarEgresosExcel(
        DateTime? desde,
        DateTime? hasta,
        CancellationToken cancellationToken)
    {
        var hoy = GetColombiaNow().Date;
        var inicio = (desde ?? new DateTime(hoy.Year, hoy.Month, 1)).Date;
        var fin = (hasta ?? hoy).Date;
        if (fin < inicio)
        {
            (inicio, fin) = (fin, inicio);
        }

        var hastaExclusivo = fin < DateTime.MaxValue.Date ? fin.AddDays(1) : DateTime.MaxValue;
        var minima = CensoVisibility.FechaEgresoMinima;

        // Agudos: con fecha de alta en el rango, o sin fecha de alta e ingreso en el rango.
        var agudos = await _context.Censos.AsNoTracking()
            .Where(CensoVisibility.EditableRecord(_context))
            .Where(x => x.Estado != null
                && EF.Functions.ILike(x.Estado, "%alta%")
                && !EF.Functions.ILike(x.Estado, "%cancelado%")
                && !EF.Functions.ILike(x.Estado, "%rechazado%"))
            .Where(x => (x.FechaAlta >= minima && x.FechaAlta >= inicio && x.FechaAlta < hastaExclusivo)
                || ((x.FechaAlta == null || x.FechaAlta < minima) && x.FechaIngreso >= inicio && x.FechaIngreso < hastaExclusivo))
            .Select(x => new EgresoDelInforme
            {
                Programa = CensoProgramas.Agudos,
                CensoPacienteId = x.CensoPacienteId,
                FechaIngreso = x.FechaIngreso,
                FechaEgreso = x.FechaAlta >= minima ? x.FechaAlta : null,
                EstadoAlta = x.Estado,
                TipoIdentificacion = x.TipoIdentificacion,
                NumeroIdentificacion = x.NumeroIdentificacion,
                NombrePaciente = x.NombrePaciente,
                Edad = x.Edad,
                Telefono = x.Telefono1,
                Direccion = x.Direccion,
                Municipio = x.MunicipioResidencia,
                Asegurador = x.Asegurador,
                CodigoCie10 = x.CodigoCie10,
                Diagnostico = x.DiagnosticoDescriptivo,
                GestionoAlta = x.NombreQuienGestionaAlta
            })
            .ToListAsync(cancellationToken);

        // Programa crónicos: con egreso real en el rango, o inactivo sin fecha de egreso e ingreso en
        // el rango (el estado inactivo es su otra señal de cierre, ver EsCronicoCerrado).
        var cronicos = await _context.CensoCronicos.AsNoTracking()
            .Where(x => (x.FechaEgreso >= minima && x.FechaEgreso >= inicio && x.FechaEgreso < hastaExclusivo)
                || ((x.FechaEgreso == null || x.FechaEgreso < minima)
                    && x.EstadoPaciente != null && EF.Functions.ILike(x.EstadoPaciente, CronicoEstadoInactivo)
                    && x.FechaIngreso >= inicio && x.FechaIngreso < hastaExclusivo))
            .Select(x => new EgresoDelInforme
            {
                Programa = CensoProgramas.Cronicos,
                CensoPacienteId = x.CensoPacienteId,
                FechaIngreso = x.FechaIngreso,
                FechaEgreso = x.FechaEgreso >= minima ? x.FechaEgreso : null,
                EstadoAlta = x.EstadoPaciente,
                MotivoEgreso = x.MotivoEgreso,
                TipoIdentificacion = x.TipoIdentificacion,
                NumeroIdentificacion = x.NumeroIdentificacion,
                NombrePaciente = x.NombrePaciente,
                Edad = x.Edad,
                Genero = x.Genero,
                Direccion = x.Direccion,
                Municipio = x.MunicipioResidencia,
                CodigoCie10 = x.DiagnosticoCronicoCie10,
                Diagnostico = x.GrupoPatologiaCronica
            })
            .ToListAsync(cancellationToken);

        var egresos = agudos.Concat(cronicos).ToList();
        var ids = egresos.Where(x => x.CensoPacienteId.HasValue).Select(x => x.CensoPacienteId!.Value).Distinct().ToList();
        var maestros = await _context.CensoPacientes.AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var porNombre = StringComparer.Create(CultureInfo.GetCultureInfo("es-CO"), ignoreCase: true);
        IReadOnlyList<string?> Fila(EgresoDelInforme e)
        {
            var m = e.CensoPacienteId is long id && maestros.TryGetValue(id, out var maestro) ? maestro : null;
            static string? Texto(string? valor) => string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();
            var dias = e.FechaEgreso is { } egreso && egreso.Date >= e.FechaIngreso.Date
                ? (egreso.Date - e.FechaIngreso.Date).Days.ToString(CultureInfo.InvariantCulture)
                : null;
            return
            [
                e.FechaEgreso is { } f ? FechaExportable.Fecha(f) : null,
                CensoProgramas.Nombre(e.Programa),
                FechaExportable.Fecha(e.FechaIngreso),
                dias,
                EstadoDelAlta(e.Programa, e.EstadoAlta),
                Texto(e.MotivoEgreso),
                Texto(m?.TipoIdentificacion) ?? e.TipoIdentificacion,
                Texto(m?.NumeroIdentificacion) ?? e.NumeroIdentificacion,
                Texto(m?.NombrePaciente) ?? e.NombrePaciente,
                (m?.Edad ?? e.Edad).ToString(CultureInfo.InvariantCulture),
                Texto(m?.Genero) ?? Texto(e.Genero),
                Texto(m?.Telefono1) ?? Texto(e.Telefono),
                Texto(m?.Direccion) ?? Texto(e.Direccion),
                Texto(m?.MunicipioResidencia) ?? Texto(e.Municipio),
                Texto(m?.Asegurador) ?? Texto(e.Asegurador),
                Texto(e.CodigoCie10),
                Texto(e.Diagnostico),
                Texto(e.GestionoAlta)
            ];
        }

        var conFecha = egresos
            .Where(x => x.FechaEgreso.HasValue)
            .OrderBy(x => x.FechaEgreso!.Value.Date)
            .ThenBy(x => Array.IndexOf(CensoProgramas.Todos, x.Programa))
            .ThenBy(x => x.NombrePaciente.Trim(), porNombre)
            .Select(Fila)
            .ToList();
        var sinFecha = egresos
            .Where(x => !x.FechaEgreso.HasValue)
            .OrderBy(x => x.FechaIngreso.Date)
            .ThenBy(x => Array.IndexOf(CensoProgramas.Todos, x.Programa))
            .ThenBy(x => x.NombrePaciente.Trim(), porNombre)
            .Select(Fila)
            .ToList();

        int[] fechas = [0, 2];
        int[] numeros = [3, 9];
        var libro = ExcelWorkbookWriter.BuildMultiSheetWorkbook(
            [
                new ExcelWorkbookWriter.TableSheet("Egresos", EncabezadosEgresos, conFecha, fechas, numeros),
                new ExcelWorkbookWriter.TableSheet("Sin fecha de egreso", EncabezadosEgresos, sinFecha, fechas, numeros)
            ],
            DateTime.UtcNow,
            "Informe de egresos");

        return File(libro, TipoXlsx, $"censo_egresos_{inicio:yyyyMMdd}_{fin:yyyyMMdd}.xlsx");
    }

    /// <summary>
    /// El estado tal como lo dice cada censo. Agudos lo guarda sin tildes; crónicos usa
    /// «Inactivo» para el paciente que salió del programa.
    /// </summary>
    private static string? EstadoDelAlta(string programa, string? estado)
    {
        if (string.IsNullOrWhiteSpace(estado))
        {
            return null;
        }

        var limpio = estado.Trim();
        return programa == CensoProgramas.Cronicos
            ? EstadoPacienteCronicoTexto(limpio)
            : limpio.Replace("Cronico", "Crónico", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class EgresoDelInforme
    {
        public string Programa { get; init; } = string.Empty;
        public long? CensoPacienteId { get; init; }
        public DateTime FechaIngreso { get; init; }
        public DateTime? FechaEgreso { get; init; }
        public string? EstadoAlta { get; init; }
        public string? MotivoEgreso { get; init; }
        public string TipoIdentificacion { get; init; } = string.Empty;
        public string NumeroIdentificacion { get; init; } = string.Empty;
        public string NombrePaciente { get; init; } = string.Empty;
        public int Edad { get; init; }
        public string? Genero { get; init; }
        public string? Telefono { get; init; }
        public string? Direccion { get; init; }
        public string? Municipio { get; init; }
        public string? Asegurador { get; init; }
        public string? CodigoCie10 { get; init; }
        public string? Diagnostico { get; init; }
        public string? GestionoAlta { get; init; }
    }
}
