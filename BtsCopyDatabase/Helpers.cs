using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbContext.BtsCopyDatabase
{
    public class Helpers
    {
        public static List<RecordSliceRow> LoadRecordByChunks(BtsDbContext btsDb, List<string> barcodes, int chunkSize = 500)
        {
            var allRows = new List<RecordSliceRow>();

            foreach (var chunk in barcodes.Chunk(chunkSize))
            {
                string[] names = chunk.Select((_, i) => $"@p{i}").ToArray();
                string inClause = string.Join(", ", names);

                //latest test per barcode = one index lookup each (ix_record_barcode_upload_date_test);
                //a ROW_NUMBER() window over every record row took ~33s per 250 barcodes and hit the 30s command timeout
                string sql = $@"
                    SELECT
                        r.Cell_Barcode AS CellBarcode, 
                        r.seq_id       AS SeqId, 
                        r.Step_Name    AS StepName, 
                        r.DBCSig       AS DBCSig, 
                        r.Aux_Vmax     AS AuxVmax, 
                        r.Aux_Vmin     AS AuxVmin, 
                        r.AuxDiffVolt  AS AuxDiffVolt, 
                        r.Test_ID      AS TestId 
                    FROM (
                        SELECT
                            b.Cell_Barcode,
                            (SELECT r2.Test_ID FROM bts_copy.record r2
                             WHERE r2.Cell_Barcode = b.Cell_Barcode AND r2.DataUploadTag = '1'
                             ORDER BY r2.`Date` DESC, r2.Test_ID DESC LIMIT 1) AS TestId
                        FROM (SELECT DISTINCT Cell_Barcode FROM bts_copy.record WHERE Cell_Barcode IN ({inClause})) b
                    ) l
                    JOIN bts_copy.record r
                      ON r.Cell_Barcode = l.Cell_Barcode
                     AND r.Test_ID      = l.TestId
                    WHERE r.Step_Name = 'cc_dchg'
                    ORDER BY r.Cell_Barcode, r.seq_id;";
                var sqlParams = chunk.Select((barcode, i) => new MySqlParameter($"@p{i}", barcode)).ToArray();
                var rows = btsDb.Set<RecordSliceRow>()
                    .FromSqlRaw(sql, sqlParams)
                    .AsNoTracking()
                    .ToList();

                allRows.AddRange(rows);
            }
            return allRows;
        }

        public static double? GetModuleCapacity(string moduleNumber)
        {
            double? capacity = null;
            using (var db = new BtsDbContext())
            {
                capacity = db.record
                    .Where(r => r.CellBarcode == moduleNumber
                             && r.StepName == "cc_dchg"
                             && r.TestId == db.record
                                 .Where(r2 => r2.CellBarcode == moduleNumber)
                                 .OrderByDescending(r2 => r2.Date)
                                 .Select(r2 => r2.TestId)
                                 .FirstOrDefault())
                    .OrderByDescending(r => r.SeqId)
                    .Select(r => r.Capacity)
                    .FirstOrDefault();
            }
            return capacity;
        }

        public static VoltageData? LoadSingleModuleDBCData(string moduleNumber, int minTestLength)
        {
            using (var db = new BtsDbContext())
            {
                VoltageData? voltageData = new VoltageData();
                Dictionary<int, double> cellVs = new();

                var result = db.record
                    .Where(r => r.CellBarcode == moduleNumber
                             && r.StepName == "cc_dchg"
                             && r.TestId == db.record
                                 .Where(r2 => r2.CellBarcode == moduleNumber
                                           && r2.DataUploadTag == "1")
                                 .OrderByDescending(r2 => r2.Date)
                                 .Select(r2 => r2.TestId)
                                 .FirstOrDefault())
                    .OrderBy(r => r.SeqId)
                    .Select(r => new
                    {
                        r.SeqId,
                        r.DBCSig
                    })
                    .ToList();
                foreach (var e in result)
                {
                    if (e.DBCSig == null) throw new Exception($"Unable to find the dbc info for {moduleNumber}");
                    DBCSig? dbcSig = JsonSerializer.Deserialize<DBCSig?>(e.DBCSig);
                    if (dbcSig == null || dbcSig.LowCellVoltage == null || dbcSig.HighCellVoltage == null ||
                        dbcSig.LowCellVoltage == 0 || dbcSig.HighCellVoltage == 0)
                        return null;
                    voltageData.LowCellVoltage.Add((double)dbcSig.LowCellVoltage);
                    voltageData.HighCellVoltage.Add((double)dbcSig.HighCellVoltage);
                    cellVs[e.SeqId] = ((double)dbcSig.HighCellVoltage - (double)dbcSig.LowCellVoltage);
                }
                if (voltageData.LowCellVoltage.Count < minTestLength || voltageData.HighCellVoltage.Count < minTestLength)
                    return null;

                voltageData.TdeltaV = cellVs.MinBy(kvp => kvp.Key).Value;
                voltageData.BdeltaV = cellVs.MaxBy(kvp => kvp.Key).Value;
                return voltageData;
            }

        }

        public static VoltageData? LoadSingleModuleAuxData(string moduleNumber, int mintestLength)
        {
            using (var db = new BtsDbContext())
            {
                VoltageData voltageData = new VoltageData();
                Dictionary<int, double> cellVs = new();
                var result = db.record
                    .Where(r => r.CellBarcode == moduleNumber
                             && r.StepName == "cc_dchg"
                             && r.TestId == db.record
                                 .Where(r2 => r2.CellBarcode == moduleNumber
                                           && r2.DataUploadTag == "1")
                                 .OrderByDescending(r2 => r2.Date)
                                 .Select(r2 => r2.TestId)
                                 .FirstOrDefault())
                    .OrderBy(r => r.SeqId)
                    .Select(r => new
                    {
                        r.AuxVmax,
                        r.AuxVmin,
                        r.AuxDiffVolt,
                        r.SeqId
                    })
                    .ToList();
                foreach (var e in result)
                {
                    double? lowV = (double?)e.AuxVmin;
                    double? highV = (double?)e.AuxVmax;
                    double? diffVolt = (double?)e.AuxDiffVolt;
                    if (lowV == null || highV == null || diffVolt == null) return null;
                    voltageData.LowCellVoltage.Add((double)lowV);
                    voltageData.HighCellVoltage.Add((double)highV);

                    cellVs[e.SeqId] = (double)diffVolt;
                }

                if (voltageData.LowCellVoltage.Count < mintestLength || voltageData.HighCellVoltage.Count < mintestLength)
                    return null;
                voltageData.TdeltaV = cellVs.MinBy(kvp => kvp.Key).Value;
                voltageData.BdeltaV = cellVs.MaxBy(kvp => kvp.Key).Value;
                return voltageData;
            }
        }
    }

    public class DBCSig
    {
        [JsonPropertyName("Low_Cell_Voltage")]
        public double? LowCellVoltage { get; set; }
        [JsonPropertyName("High_Cell_Voltage")]
        public double? HighCellVoltage { get; set; }
        [JsonPropertyName("Low_Cell")]
        [JsonInclude]
        internal double? LowCell { set => LowCellVoltage = value; }
        [JsonPropertyName("High_Cell")]
        [JsonInclude]
        internal double? HighCell { set => HighCellVoltage = value; }
        [JsonPropertyName("MinCellV")]
        [JsonInclude]
        internal double? MinCellV { set => LowCellVoltage = value; }
        [JsonPropertyName("MaxCellV")]
        [JsonInclude]
        internal double? MaxCellV { set => HighCellVoltage = value; }

    }

    public class VoltageData
    {
        public List<double> LowCellVoltage { get; set; } = new List<double>();
        public List<double> HighCellVoltage { get; set; } = new List<double>();
        public double? TdeltaV { get; set; }
        public double? BdeltaV { get; set; }
    }
}
