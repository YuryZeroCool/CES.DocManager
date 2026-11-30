using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using CES.Domain.Models.Request.Mes.Acts;
using CES.Domain.Models.Response.Act;

namespace CES.Domain.Services
{
    public static class VehicleReportAggregator
    {
        private static readonly Regex DiameterRegex = new(@"(\d+)\s*мм", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<VehicleReportRow> Build(IEnumerable<(string CarNumber, List<Work>? Works)> acts)
        {
            var reportMap = new Dictionary<string, VehicleReportRow>(StringComparer.OrdinalIgnoreCase);

            foreach (var act in acts)
            {
                var carNumber = string.IsNullOrWhiteSpace(act.CarNumber)
                    ? "Без номера"
                    : act.CarNumber.Trim();

                if (!reportMap.TryGetValue(carNumber, out var row))
                {
                    row = new VehicleReportRow { CarNumber = carNumber };
                    reportMap[carNumber] = row;
                }

                if (act.Works is null)
                {
                    continue;
                }

                foreach (var work in act.Works)
                {
                    Accumulate(row, work);
                }
            }

            return reportMap.Values
                .OrderBy(x => x.CarNumber, StringComparer.Create(new CultureInfo("ru-RU"), false))
                .Select(Round)
                .ToList();
        }

        private static void Accumulate(VehicleReportRow row, Work work)
        {
            var name = NormalizeName(work.Name);
            var count = ParseCount(work.Count);

            if (name == "заправка воды")
            {
                row.WaterCount += count;
                return;
            }

            if (name == "пробег")
            {
                row.MileageCount += count;
                return;
            }

            if (name.StartsWith("работа установки", StringComparison.Ordinal))
            {
                row.InstallationHours += count;
                return;
            }

            if (!name.Contains("прочистка", StringComparison.Ordinal))
            {
                return;
            }

            var match = DiameterRegex.Match(name);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var diameter))
            {
                return;
            }

            switch (diameter)
            {
                case 100:
                    row.Cleaning100 += count;
                    break;
                case 150:
                    row.Cleaning150 += count;
                    break;
                case 200:
                    row.Cleaning200 += count;
                    break;
                case 300:
                    row.Cleaning300 += count;
                    break;
            }
        }

        private static string NormalizeName(string name)
        {
            return WebUtility.HtmlDecode(name ?? string.Empty).Trim().ToLowerInvariant();
        }

        private static decimal ParseCount(string count)
        {
            if (string.IsNullOrWhiteSpace(count))
            {
                return 0;
            }

            var normalized = count.Replace(',', '.');
            return decimal.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
        }

        private static VehicleReportRow Round(VehicleReportRow row)
        {
            return new VehicleReportRow
            {
                CarNumber = row.CarNumber,
                WaterCount = Math.Round(row.WaterCount, 2, MidpointRounding.AwayFromZero),
                Cleaning100 = Math.Round(row.Cleaning100, 2, MidpointRounding.AwayFromZero),
                Cleaning150 = Math.Round(row.Cleaning150, 2, MidpointRounding.AwayFromZero),
                Cleaning200 = Math.Round(row.Cleaning200, 2, MidpointRounding.AwayFromZero),
                Cleaning300 = Math.Round(row.Cleaning300, 2, MidpointRounding.AwayFromZero),
                InstallationHours = Math.Round(row.InstallationHours, 2, MidpointRounding.AwayFromZero),
                MileageCount = Math.Round(row.MileageCount, 2, MidpointRounding.AwayFromZero),
            };
        }
    }
}
