using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Nexa.Data;
using Nexa.Data.Entities;
using Nexa.Helpers;

namespace Nexa.Controllers;

/// <summary>
/// Informe de egresos de agudos, Programa crónicos y clínica de heridas: una fila por paciente dado
/// de alta, con el programa del que egresó, la fecha de ingreso y la de egreso.
///
/// Qué cuenta como egreso:
/// - Agudos: una atención con estado de alta («Aceptado alta», «Cronico alta», «Alta Estancia
///   Prolongada») y su fecha de alta. Las canceladas y rechazadas cierran la atención pero nunca se
///   prestaron: no son altas. Tampoco las copias internas de despacho a farmacia.
/// - Programa crónicos: una atención con fecha de egreso real (la 0001-01-01 de las cargas antiguas
///   no es un egreso, <see cref="CensoVisibility.HayEgreso"/>).
/// - Clínica de heridas: una atención con fecha de egreso real. Va en su propia hoja y dice con qué
///   programa base convivió: el paciente tuvo una atención de agudos o de crónicos que se cruza con
///   su estancia en heridas (del ingreso al egreso). Heridas exige uno de los dos, pero puede haber
///   ninguno (cargas anteriores a la regla) o los dos a la vez, y así se dice.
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

        // Clínica de heridas: con egreso real en el rango, o cerrada (estado distinto de activo) sin
        // fecha de egreso e ingreso en el rango.
        var heridas = await _context.CensoClinicaHeridas.AsNoTracking()
            .Where(x => (x.FechaEgreso >= minima && x.FechaEgreso >= inicio && x.FechaEgreso < hastaExclusivo)
                || ((x.FechaEgreso == null || x.FechaEgreso < minima)
                    && x.Estado != null && !EF.Functions.ILike(x.Estado, "Activo")
                    && x.FechaIngresoPrograma >= inicio && x.FechaIngresoPrograma < hastaExclusivo))
            .Select(x => new EgresoDelInforme
            {
                Programa = CensoProgramas.ClinicaHeridas,
                CensoPacienteId = x.CensoPacienteId,
                FechaIngreso = x.FechaIngresoPrograma,
                FechaEgreso = x.FechaEgreso >= minima ? x.FechaEgreso : null,
                EstadoAlta = x.Estado,
                MotivoEgreso = x.MotivoEgreso,
                TipoIdentificacion = x.TipoIdentificacion,
                NumeroIdentificacion = x.NumeroIdentificacion,
                NombrePaciente = x.NombrePaciente,
                Edad = x.Edad,
                Genero = x.Genero,
                Direccion = x.Direccion,
                Municipio = x.MunicipioResidencia,
                Asegurador = x.Asegurador,
                CodigoCie10 = x.CodigoCie10,
                Diagnostico = x.DiagnosticoDescriptivo
            })
            .ToListAsync(cancellationToken);

        var heridasConBase = await ConProgramaBaseAsync(heridas, cancellationToken);

        var egresos = agudos.Concat(cronicos).Concat(heridasConBase).ToList();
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
                e.Rotulo ?? CensoProgramas.Nombre(e.Programa),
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
            .Where(x => x.FechaEgreso.HasValue && x.Programa != CensoProgramas.ClinicaHeridas)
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
        var deHeridas = heridasConBase
            .Where(x => x.FechaEgreso.HasValue)
            .OrderBy(x => x.FechaEgreso!.Value.Date)
            .ThenBy(x => x.Rotulo, StringComparer.Ordinal)
            .ThenBy(x => x.NombrePaciente.Trim(), porNombre)
            .Select(Fila)
            .ToList();

        int[] fechas = [0, 2];
        int[] numeros = [3, 9];
        var libro = ExcelWorkbookWriter.BuildMultiSheetWorkbook(
            [
                new ExcelWorkbookWriter.TableSheet("Egresos", EncabezadosEgresos, conFecha, fechas, numeros),
                new ExcelWorkbookWriter.TableSheet("Sin fecha de egreso", EncabezadosEgresos, sinFecha, fechas, numeros),
                new ExcelWorkbookWriter.TableSheet("Clínica de heridas", EncabezadosEgresos, deHeridas, fechas, numeros)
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

    /// <summary>
    /// Rotula cada egreso de clínica de heridas con el programa base que tuvo mientras estuvo en
    /// heridas: una atención de agudos efectiva (sin canceladas ni rechazadas) o de crónicos cuyo
    /// periodo se cruza con la estancia en heridas. El periodo de la atención base va de su ingreso a
    /// su alta o egreso; si sigue abierta, hasta hoy y más allá; si se cerró sin fecha, solo el día del
    /// ingreso. Una atención de heridas sin fecha de egreso se mira solo en su día de ingreso. El
    /// paciente se reconoce por su <c>CensoPacienteId</c> o por documento.
    /// </summary>
    private async Task<List<EgresoDelInforme>> ConProgramaBaseAsync(
        IReadOnlyList<EgresoDelInforme> heridas,
        CancellationToken ct)
    {
        if (heridas.Count == 0)
        {
            return [];
        }

        static string Doc(string? valor) => (valor ?? string.Empty).Trim().ToUpperInvariant();
        var minima = CensoVisibility.FechaEgresoMinima;
        var docs = heridas.Select(x => Doc(x.NumeroIdentificacion)).Where(x => x.Length > 0).Distinct().ToList();
        var ids = heridas.Where(x => x.CensoPacienteId.HasValue).Select(x => x.CensoPacienteId!.Value).Distinct().ToList();

        var agudos = (await _context.Censos.AsNoTracking()
                .Where(CensoVisibility.EditableRecord(_context))
                .Where(x => x.Estado == null
                    || (!EF.Functions.ILike(x.Estado, "%cancelado%") && !EF.Functions.ILike(x.Estado, "%rechazado%")))
                .Where(x => docs.Contains(x.NumeroIdentificacion.Trim().ToUpper())
                    || (x.CensoPacienteId != null && ids.Contains(x.CensoPacienteId.Value)))
                .Select(x => new { x.NumeroIdentificacion, x.CensoPacienteId, x.FechaIngreso, x.FechaAlta, x.Estado })
                .ToListAsync(ct))
            .Select(x => (Doc: Doc(x.NumeroIdentificacion), x.CensoPacienteId, Inicio: x.FechaIngreso.Date,
                Fin: x.FechaAlta >= minima ? x.FechaAlta.Value.Date
                    : x.Estado != null && x.Estado.Contains("alta", StringComparison.OrdinalIgnoreCase) ? x.FechaIngreso.Date
                    : DateTime.MaxValue.Date))
            .ToList();

        var cronicos = (await _context.CensoCronicos.AsNoTracking()
                .Where(x => docs.Contains(x.NumeroIdentificacion.Trim().ToUpper())
                    || (x.CensoPacienteId != null && ids.Contains(x.CensoPacienteId.Value)))
                .Select(x => new { x.NumeroIdentificacion, x.CensoPacienteId, x.FechaIngreso, x.FechaEgreso, x.EstadoPaciente })
                .ToListAsync(ct))
            .Select(x => (Doc: Doc(x.NumeroIdentificacion), x.CensoPacienteId, Inicio: x.FechaIngreso.Date,
                Fin: CensoVisibility.HayEgreso(x.FechaEgreso) ? x.FechaEgreso!.Value.Date
                    : string.Equals(x.EstadoPaciente, CronicoEstadoInactivo, StringComparison.OrdinalIgnoreCase) ? x.FechaIngreso.Date
                    : DateTime.MaxValue.Date))
            .ToList();

        bool Convive(EgresoDelInforme h, IEnumerable<(string Doc, long? CensoPacienteId, DateTime Inicio, DateTime Fin)> bases)
        {
            var desde = h.FechaIngreso.Date;
            var hasta = (h.FechaEgreso ?? h.FechaIngreso).Date;
            var doc = Doc(h.NumeroIdentificacion);
            return bases.Any(b =>
                ((h.CensoPacienteId.HasValue && b.CensoPacienteId == h.CensoPacienteId) || (doc.Length > 0 && b.Doc == doc))
                && b.Inicio <= hasta
                && b.Fin >= desde);
        }

        string? DescripcionCie10(string? codigo) =>
            codigo is not null && ClinicaHeridasCie10Values.TryGetValue(codigo.Trim(), out var descripcion) ? descripcion : null;

        return heridas
            .Select(h => new EgresoDelInforme
            {
                Programa = h.Programa,
                Rotulo = (Convive(h, agudos), Convive(h, cronicos)) switch
                {
                    (true, true) => "Clínica de heridas + agudos + crónicos",
                    (true, false) => "Clínica de heridas + agudos",
                    (false, true) => "Clínica de heridas + crónicos",
                    _ => "Clínica de heridas"
                },
                CensoPacienteId = h.CensoPacienteId,
                FechaIngreso = h.FechaIngreso,
                FechaEgreso = h.FechaEgreso,
                EstadoAlta = h.EstadoAlta,
                MotivoEgreso = h.MotivoEgreso,
                TipoIdentificacion = h.TipoIdentificacion,
                NumeroIdentificacion = h.NumeroIdentificacion,
                NombrePaciente = h.NombrePaciente,
                Edad = h.Edad,
                Genero = h.Genero,
                Direccion = h.Direccion,
                Municipio = h.Municipio,
                Asegurador = h.Asegurador,
                CodigoCie10 = h.CodigoCie10,
                // La descripción sale del catálogo del programa: algunos registros de L039 guardaron
                // la de L309.
                Diagnostico = DescripcionCie10(h.CodigoCie10) ?? h.Diagnostico
            })
            .ToList();
    }

    private sealed class EgresoDelInforme
    {
        public string Programa { get; init; } = string.Empty;

        /// <summary>Rótulo del programa cuando no basta el nombre del censo (heridas con su base).</summary>
        public string? Rotulo { get; init; }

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
