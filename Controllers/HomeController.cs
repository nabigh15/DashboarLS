using Dapper;
using DashboardLS.Models;
using DashboardLS.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace DashboardLS.Controllers
{
    public class HomeController : Controller
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<HomeController> _logger;

        // ══════════════════════════════════════════════════════
        // ⚠️ SESUAIKAN: Jam kerja LS
        // ══════════════════════════════════════════════════════
        private readonly List<(TimeSpan Start, TimeSpan End)> RegularBreakTimes = new()
        {
            (new TimeSpan(9, 30, 0),  new TimeSpan(9, 35, 0)),
            (new TimeSpan(11, 40, 0), new TimeSpan(12, 25, 0)),
            (new TimeSpan(14, 30, 0), new TimeSpan(14, 35, 0))
        };
        private readonly List<(TimeSpan Start, TimeSpan End)> FridayBreakTimes = new()
        {
            (new TimeSpan(9, 30, 0),  new TimeSpan(9, 35, 0)),
            (new TimeSpan(11, 50, 0), new TimeSpan(13, 15, 0)),
            (new TimeSpan(14, 30, 0), new TimeSpan(14, 35, 0))
        };

        public HomeController(IConfiguration configuration, ILogger<HomeController> logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public IActionResult Index() { return View(); }

        [HttpGet]
        public async Task<IActionResult> GetDashboardData()
        {
            var viewModel = new DashboardViewModel();
            string connStr = _configuration.GetConnectionString("DefaultConnection");

            using var connection = new SqlConnection(connStr);
            await connection.OpenAsync();

            // ── Assembly Achievement: ambil dari FINAL1 saja ──
            try
            {
                var sql = @"S
    SELECT TOP 1
        Actual,
        Target,
        DailyPlan
    FROM dbo.FINAL1
    WHERE CONVERT(date, Date) = CONVERT(date, GETDATE())
    ORDER BY Date DESC";

                var row = await connection.QuerySingleOrDefaultAsync<dynamic>(sql);
                if (row != null)
                {
                    viewModel.LineFinal = new LineData
                    {
                        TotalActual = row.Actual != null ? (int)row.Actual : 0,
                        TotalPlan = row.Target != null ? (int)row.Target : 0,
                        DailyPlan = row.DailyPlan != null ? (int)row.DailyPlan : 0
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error query FINAL1");
            }

            // ── Defect by Category ──
            var defectQuery = @"
        SELECT Station AS Category, SUM(Quantity) AS Count
        FROM dbo.DEFECTT
        WHERE CONVERT(date, DateTime) = CONVERT(date, GETDATE())
        GROUP BY Station
        ORDER BY SUM(Quantity) DESC";

            var defects = await connection.QueryAsync<dynamic>(defectQuery);
            viewModel.DefectsByCategory = defects.Select(d => new DefectCategory
            {
                Category = d.Category,
                Count = (int)d.Count
            }).ToList();

            // ── Loss Time ──
            viewModel.LossTimeFinal = await GetLossTimeDataAsync(connection, "MCH2-01");

            return Json(viewModel);
        }

        // ════════════════════════════════════════════════════════════
        // MACHINE NAMES — tidak ada perubahan, sudah sama dengan AC
        // ════════════════════════════════════════════════════════════
        [HttpGet]
        public IActionResult GetMachineNamesFromDB()
        {
            try
            {
                var connStr = _configuration.GetConnectionString("Machine");
                // ⚠️ SESUAIKAN: Pastikan connection string "Machine" di appsettings.json benar

                if (string.IsNullOrEmpty(connStr))
                    return StatusCode(500, new { error = "Connection string 'Machine' tidak ditemukan di appsettings.json" });

                using var conn = new SqlConnection(connStr);
                try { conn.Open(); }
                catch (SqlException sqlEx)
                {
                    _logger.LogError(sqlEx, "Gagal koneksi ke DB Machine");
                    return StatusCode(500, new { error = "Gagal koneksi ke database", message = sqlEx.Message });
                }

                var query = @"
                    SELECT DISTINCT LOWER(TRIM([MachineName])) AS MachineName
                    FROM [dbo].[MachineEfficiency]
                    ORDER BY MachineName";

                using var cmd = new SqlCommand(query, conn);
                cmd.CommandTimeout = 30;
                using var reader = cmd.ExecuteReader();

                var names = new List<string>();
                while (reader.Read())
                {
                    var name = reader["MachineName"]?.ToString();
                    if (!string.IsNullOrEmpty(name)) names.Add(name);
                }

                return Ok(new { data = names });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetMachineNamesFromDB gagal");
                return StatusCode(500, new { error = "Gagal memuat data mesin", message = ex.Message });
            }
        }

        // ════════════════════════════════════════════════════════════
        // [FIX #3] MACHINE EFFICIENCY FROM DB
        // Sebelum : error handling minim, susah debug
        // Sesudah : debug info detail seperti AC (cek connstr, cek koneksi, rowcount)
        // ════════════════════════════════════════════════════════════
        [HttpGet]
        public IActionResult GetMachineEfficiencyFromDB([FromQuery] int? month, [FromQuery] int? year)
        {
            int m = month ?? DateTime.Now.Month;
            int y = year ?? DateTime.Now.Year;

            try
            {
                var connStr = _configuration.GetConnectionString("Machine");

                // DEBUG 1: Cek connection string
                if (string.IsNullOrEmpty(connStr))
                    return StatusCode(500, new
                    {
                        error = "Connection string 'Machine' tidak ditemukan di appsettings.json",
                        availableConnections = _configuration
                            .GetSection("ConnectionStrings")
                            .GetChildren()
                            .Select(c => c.Key)
                            .ToList(),
                        instruction = "Tambahkan 'Machine' connection string di appsettings.json"
                    });

                using var conn = new SqlConnection(connStr);

                // DEBUG 2: Cek koneksi ke database
                try { conn.Open(); }
                catch (SqlException sqlEx)
                {
                    _logger.LogError(sqlEx, "Gagal koneksi ke DB Machine");
                    return StatusCode(500, new
                    {
                        error = "Gagal koneksi ke database",
                        message = sqlEx.Message,
                        lineNumber = sqlEx.LineNumber,
                        instruction = "Cek: (1) Server name, (2) Database name, (3) Username/Password"
                    });
                }

                var query = @"
                    SELECT
                        LOWER(TRIM([MachineName]))                                    AS MachineName,
                        CAST(ROUND(AVG(CAST([OEE]            AS FLOAT)), 1) AS FLOAT) AS OEE,
                        CAST(ROUND(AVG(CAST([OperatingRatio] AS FLOAT)), 1) AS FLOAT) AS OperatingRatio,
                        CAST(ROUND(AVG(CAST([Ability]        AS FLOAT)), 1) AS FLOAT) AS Ability,
                        CAST(ROUND(AVG(CAST([Quality]        AS FLOAT)), 1) AS FLOAT) AS Quality
                    FROM [dbo].[MachineEfficiency]
                    WHERE MONTH([Date]) = @Month AND YEAR([Date]) = @Year
                    GROUP BY LOWER(TRIM([MachineName]))
                    ORDER BY MachineName";

                using var cmd = new SqlCommand(query, conn);
                cmd.Parameters.AddWithValue("@Month", m);
                cmd.Parameters.AddWithValue("@Year", y);
                cmd.CommandTimeout = 30;

                using var reader = cmd.ExecuteReader();
                var result = new List<object>();
                int rowCount = 0;

                while (reader.Read())
                {
                    rowCount++;
                    result.Add(new
                    {
                        machineName = reader["MachineName"]?.ToString() ?? "-",
                        oEE = reader.IsDBNull(reader.GetOrdinal("OEE")) ? (double?)null : reader.GetDouble(reader.GetOrdinal("OEE")),
                        operatingRatio = reader.IsDBNull(reader.GetOrdinal("OperatingRatio")) ? (double?)null : reader.GetDouble(reader.GetOrdinal("OperatingRatio")),
                        ability = reader.IsDBNull(reader.GetOrdinal("Ability")) ? (double?)null : reader.GetDouble(reader.GetOrdinal("Ability")),
                        quality = reader.IsDBNull(reader.GetOrdinal("Quality")) ? (double?)null : reader.GetDouble(reader.GetOrdinal("Quality"))
                    });
                }

                // DEBUG 3: Info data yang diterima
                if (rowCount == 0)
                    return Ok(new
                    {
                        warning = $"Tidak ada data untuk bulan {m}/{y}",
                        data = result,
                        queriedMonth = m,
                        queriedYear = y,
                        rowCount = 0,
                        instruction = "Cek apakah tabel MachineEfficiency ada data dengan MONTH/YEAR tersebut"
                    });

                return Ok(new { data = result, rowCount, queriedMonth = m, queriedYear = y });
            }
            catch (SqlException sqlEx)
            {
                _logger.LogError(sqlEx, "SQL error di GetMachineEfficiencyFromDB");
                return StatusCode(500, new
                {
                    error = "SQL Error",
                    message = sqlEx.Message,
                    lineNumber = sqlEx.LineNumber,
                    number = sqlEx.Number,
                    instruction = "Cek: (1) Nama tabel, (2) Nama kolom, (3) Syntax query"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetMachineEfficiencyFromDB gagal");
                return StatusCode(500, new
                {
                    error = "Error umum",
                    message = ex.Message,
                    type = ex.GetType().Name,
                    innerException = ex.InnerException?.Message
                });
            }
        }

        // ════════════════════════════════════════════════════════════
        // [FIX #2] PRIVATE: GET LINE DATA
        // Sebelum : try-catch per query → silent error, data jadi 0 tanpa peringatan
        // Sesudah : satu try-catch di luar seperti AC, exception langsung naik ke caller
        // ════════════════════════════════════════════════════════════
        private async Task<LineData> GetLineDataAsync(SqlConnection connection, string machineCode)
        {
            var lineData = new LineData();

            // ── 1. Target & Aktual dari OEESN ──
            // ⚠️ SESUAIKAN: Cek kolom OEESN LS di SSMS
            // Kolom: TargetUnit, TotalUnit, SDate, MachineCode
            var oeeSql = @"
                SELECT TOP 1
                    TargetUnit AS TotalPlan,
                    TotalUnit  AS TotalActual
                FROM dbo.OEESN
                WHERE CONVERT(date, SDate) = CONVERT(date, GETDATE())
                  AND MachineCode = @MachineCode
                ORDER BY ID DESC";

            var oeeData = await connection.QuerySingleOrDefaultAsync<LineData>(
                oeeSql, new { MachineCode = machineCode });

            if (oeeData != null)
            {
                lineData.TotalPlan = oeeData.TotalPlan;
                lineData.TotalActual = oeeData.TotalActual;
            }

            // ── 2. Daily Plan dari ProductionRecords ──
            // ⚠️ SESUAIKAN: Cek kolom ProductionRecords LS di SSMS
            // Kolom: PlanId, MachineCode, Quantity, Id
            var dailyPlanQuery = @"
                WITH LatestPlan AS (
                    SELECT TOP 1 PlanId
                    FROM dbo.ProductionRecords
                    WHERE MachineCode = @MachineCode
                    ORDER BY Id DESC
                )
                SELECT ISNULL(SUM(Quantity), 0)
                FROM dbo.ProductionRecords
                WHERE PlanId      = (SELECT PlanId FROM LatestPlan)
                  AND MachineCode = @MachineCode";

            lineData.DailyPlan = await connection.ExecuteScalarAsync<int?>(
                dailyPlanQuery, new { MachineCode = machineCode }) ?? 0;

            // ── 3. Defect & Quality Rate dari NG_RPTS ──
            // ⚠️ SESUAIKAN: Cek kolom NG_RPTS LS di SSMS
            // Kolom: Date, MachineCode
            var defectQuery = @"
                SELECT COUNT(*)
                FROM dbo.NG_RPTS
                WHERE CONVERT(date, Date) = CONVERT(date, GETDATE())
                  AND MachineCode = @MachineCode";

            int totalDefects = await connection.ExecuteScalarAsync<int?>(
                defectQuery, new { MachineCode = machineCode }) ?? 0;

            lineData.TotalDefects = totalDefects;

            if (lineData.TotalActual > 0)
            {
                double defectRate = (double)totalDefects / lineData.TotalActual * 100.0;
                lineData.QualityRate = Math.Max(0, Math.Round(100.0 - defectRate, 1));
            }
            else
            {
                lineData.QualityRate = 100.0;
            }

            return lineData;
        }

        // ════════════════════════════════════════════════════════════
        // PRIVATE: GET LOSS TIME DATA — tidak ada perubahan, sudah sama dengan AC
        // ════════════════════════════════════════════════════════════
        private async Task<LossTimeData> GetLossTimeDataAsync(SqlConnection connection, string machineCode)
        {
            var data = new LossTimeData();

            // ⚠️ SESUAIKAN: Jam mulai & selesai kerja LS
            TimeSpan workDayStart = new TimeSpan(7, 7, 0);
            TimeSpan workDayEnd = new TimeSpan(15, 55, 0);

            var today = DateTime.Now;
            var breakTimes = today.DayOfWeek == DayOfWeek.Friday ? FridayBreakTimes : RegularBreakTimes;

            data.BreakTimes = breakTimes.Select(b => new BreakTime
            {
                Start = b.Start,
                End = b.End
            }).ToList();

            var currentTime = today.TimeOfDay;
            if (currentTime > workDayStart)
            {
                var effectiveEnd = currentTime > workDayEnd ? workDayEnd : currentTime;
                int totalMinutes = (int)(effectiveEnd - workDayStart).TotalMinutes;
                int totalRest = breakTimes.Sum(b =>
                {
                    if (effectiveEnd <= b.Start || workDayStart >= b.End) return 0;
                    var rs = b.Start > workDayStart ? b.Start : workDayStart;
                    var re = b.End < effectiveEnd ? b.End : effectiveEnd;
                    return (int)Math.Max(0, (re - rs).TotalMinutes);
                });
                data.WorkingTime = Math.Max(0, totalMinutes - totalRest);
            }

            for (int h = 7; h < 16; h++)
                data.HourlyEvents[h] = new List<LossEvent>();

            int totalLossSeconds = 0;

            var lossQuery = @"
                SELECT
                    DATEPART(hour,   Time) AS Hour,
                    DATEPART(minute, Time) AS StartMinute,
                    LossTime               AS DurationSeconds
                FROM dbo.AssemblyLossTime
                WHERE CONVERT(date, Date) = CONVERT(date, GETDATE())
                  AND MachineCode = @MachineCode";

            var allLossEvents = await connection.QueryAsync<dynamic>(
                lossQuery, new { MachineCode = machineCode });

            foreach (var ev in allLossEvents)
            {
                var eventTime = new TimeSpan((int)ev.Hour, (int)ev.StartMinute, 0);
                bool isDuringBreak = breakTimes.Any(b => eventTime >= b.Start && eventTime < b.End);
                if (isDuringBreak) continue;

                int hour = (int)ev.Hour;
                if (data.HourlyEvents.ContainsKey(hour))
                    data.HourlyEvents[hour].Add(new LossEvent
                    {
                        StartMinute = (int)ev.StartMinute,
                        DurationMinutes = (int)Math.Ceiling((decimal)ev.DurationSeconds / 60)
                    });

                totalLossSeconds += (int)ev.DurationSeconds;
            }

            data.LossTime = totalLossSeconds / 60;
            data.LoadTime = Math.Max(0, data.WorkingTime - data.LossTime);

            return data;
        }
    }
}