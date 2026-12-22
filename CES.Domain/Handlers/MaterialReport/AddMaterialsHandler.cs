using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CES.Domain.Models.Request.MaterialReport;
using CES.Domain.Services;
using CES.Infra;
using CES.Infra.Models.MaterialReport;
using MediatR;
using Microsoft.EntityFrameworkCore;
using NPOI.SS.UserModel;

namespace CES.Domain.Handlers.MaterialReport
{
    /// <summary>
    /// Полная синхронизация остатков материалов и партий из Excel.
    /// Все изменения выполняются в одной транзакции.
    /// </summary>
    public sealed class AddMaterialsHandler
        : IRequestHandler<AddMaterialReportRequest, Unit>
    {
        // В Excel: N (индекс 13) — количество остатка на конец периода,
        // O (индекс 14) — сумма остатка на конец периода.
        // Материал всегда в колонке B. Партия может быть в B или в C.
        private const int ProductNameColumn = 1;
        private const int PartyColumn = 2;
        private const int PriceColumn = 5;
        private const int UnitColumn = 6;
        private const int EndingCountColumn = 13;
        private const int EndingSumColumn = 14;

        private readonly DocMangerContext _ctx;
        private readonly ICurrentUserRole _currentUserRole;
        private readonly Dictionary<string, UnitEntity> _unitsByName =
            new(StringComparer.OrdinalIgnoreCase);

        public AddMaterialsHandler(
            DocMangerContext ctx,
            ICurrentUserRole currentUserRole)
        {
            _ctx = ctx;
            _currentUserRole = currentUserRole;
        }

        public async Task<Unit> Handle(
            AddMaterialReportRequest request,
            CancellationToken cancellationToken)
        {
            if (request.File == null || request.File.Length == 0)
                throw new InvalidOperationException("Файл Excel не передан или пуст.");

            var ownerRole = _currentUserRole.GetRole();
            _unitsByName.Clear();

            // Сначала полностью читаем и проверяем структуру Excel.
            // До начала транзакции база данных не изменяется.
            // NPOI читает весь файл: FreeSpire.XLS обрезает .xls после 200 строк.
            using var uploadStream = request.File.OpenReadStream();
            using var memoryStream = new MemoryStream();
            await uploadStream.CopyToAsync(memoryStream, cancellationToken);
            memoryStream.Position = 0;

            using var workbook = WorkbookFactory.Create(memoryStream);
            var sheet = workbook.GetSheetAt(0);
            var importedAccounts = ReadExcel(sheet);
            var expectedTotalSum = ReadGrandTotal(sheet);

            if (importedAccounts.Count == 0)
                throw new InvalidOperationException("В Excel не найдены строки «По счету ...».");

            _ctx.Database.SetCommandTimeout(180);

            await using var transaction = await _ctx.Database
                .BeginTransactionAsync(cancellationToken);

            try
            {
                // Создаём/получаем группы всех счетов, включая родительские.
                // Родительские счета нужны для проверки их итогов по дочерним счетам.
                var accountsByName = new Dictionary<string, ProductGroupAccountEntity>(
                    StringComparer.OrdinalIgnoreCase);

                foreach (var importedAccount in importedAccounts)
                {
                    var dbAccount = await _ctx.ProductsGroupAccount
                        .FirstOrDefaultAsync(
                            x => x.AccountName == importedAccount.Name,
                            cancellationToken);

                    if (dbAccount == null)
                    {
                        dbAccount = new ProductGroupAccountEntity
                        {
                            AccountName = importedAccount.Name
                        };

                        await _ctx.ProductsGroupAccount.AddAsync(
                            dbAccount,
                            cancellationToken);
                    }

                    accountsByName.Add(importedAccount.Name, dbAccount);
                }

                await _ctx.SaveChangesAsync(cancellationToken);

                // Синхронизируем каждый счёт из отчёта. Для родительских счетов
                // список материалов обычно пустой — это нормально: синхронизируются
                // только записи, непосредственно относящиеся к этому счёту.
                foreach (var importedAccount in importedAccounts)
                {
                    await SyncAccountAsync(
                        importedAccount,
                        accountsByName[importedAccount.Name],
                        ownerRole,
                        cancellationToken);
                }

                // Счета, которых нет в Excel, для текущей роли больше не действуют.
                // Удаляем только свободные остатки этой роли: счета общие,
                // материалы другой роли на тех же счетах сохраняются.
                await RemoveRoleMaterialsMissingFromReportAsync(
                    importedAccounts,
                    ownerRole,
                    cancellationToken);

                // Проверяем каждый заголовок счёта. Для родительского счёта
                // фактические данные включают все его дочерние счета, но каждая
                // партия учитывается только один раз.
                foreach (var importedAccount in importedAccounts)
                {
                    await CheckAccountAsync(
                        importedAccount,
                        importedAccounts,
                        accountsByName,
                        ownerRole,
                        cancellationToken);
                }

                // Общая проверка по всем счетам отчёта без повторного учёта
                // родительских итогов: суммируем партии из счетов, где есть материалы.
                var leafAccountIds = importedAccounts
                    .Where(x => x.Products.Count > 0)
                    .Select(x => accountsByName[x.Name].Id)
                    .Distinct()
                    .ToList();

                var productIds = await _ctx.Products
                    .Where(x => leafAccountIds.Contains(x.ProductGroupAccountId)
                                && x.OwnerRole == ownerRole)
                    .Select(x => x.Id)
                    .ToListAsync(cancellationToken);

                var allParties = _ctx.Parties
                    .Where(x => productIds.Contains(x.ProductId));

                var actualTotalCount = await allParties
                    .SumAsync(x => (decimal)x.Count, cancellationToken);

                var actualTotalSum = await allParties
                    .SumAsync(x => x.TotalSum, cancellationToken);

                var rootAccounts = importedAccounts
                    .Where(x => !x.Code.Contains('.'))
                    .ToList();

                if (rootAccounts.Count == 0)
                    throw new InvalidOperationException(
                        "В Excel не найден корневой счёт для общей проверки количества.");

                var expectedTotalCount = rootAccounts.Sum(x => x.ExpectedCount);

                CheckCount(
                    "Общий итог",
                    actualTotalCount,
                    expectedTotalCount);

                // Контрольная сумма берётся из строки ИТОГО, колонка O.
                CheckSum("Общий итог ИТОГО", actualTotalSum, expectedTotalSum);

                // Дополнительно проверяем, что сумма корневых итогов совпадает
                // с ИТОГО. Корневые счета между собой не должны дублировать данные.
                var rootExpectedSum = rootAccounts.Sum(x => x.ExpectedSum);
                CheckSum("Сумма корневых счетов", rootExpectedSum, expectedTotalSum);

                await transaction.CommitAsync(cancellationToken);
                return Unit.Value;
            }
            catch (System.Exception ex)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (System.Exception)
                {
                    // Исходная ошибка импорта важнее ошибки отката.
                }

                throw new InvalidOperationException(
                    $"Импорт отменён. Все изменения базы данных откачены. Причина: {ex.GetBaseException().Message}",
                    ex);
            }
        }

        private static List<ImportAccount> ReadExcel(ISheet sheet)
        {
            var result = new List<ImportAccount>();
            ImportAccount? currentAccount = null;
            ImportProduct? currentProduct = null;

            for (var rowIndex = 0; rowIndex <= sheet.LastRowNum; rowIndex++)
            {
                var row = sheet.GetRow(rowIndex);
                var firstCell = GetCellString(row, 0);

                // Строка общего итога не является счётом.
                if (firstCell.StartsWith("ИТОГО", StringComparison.OrdinalIgnoreCase))
                    break;

                // Заголовок счёта находится в колонке A.
                if (firstCell.StartsWith("По счету", StringComparison.OrdinalIgnoreCase))
                {
                    var accountCode = firstCell["По счету".Length..].Trim();
                    if (string.IsNullOrWhiteSpace(accountCode))
                    {
                        throw new InvalidOperationException(
                            $"Не указан номер счёта в строке Excel {rowIndex + 1}.");
                    }

                    if (result.Any(x => string.Equals(
                            x.Name, firstCell, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException(
                            $"Счёт «{firstCell}» повторяется в Excel.");
                    }

                    currentAccount = new ImportAccount
                    {
                        Name = firstCell,
                        Code = accountCode,
                        ExpectedCount = GetCellDecimal(row, EndingCountColumn),
                        ExpectedSum = RoundMoney(GetCellDecimal(row, EndingSumColumn))
                    };

                    result.Add(currentAccount);
                    currentProduct = null;
                    continue;
                }

                if (currentAccount == null)
                    continue;

                // Сначала распознаём партию: в разных выгрузках она бывает
                // и в колонке B, и в колонке C.
                var nameCell = GetCellString(row, ProductNameColumn);
                var partyCell = GetCellString(row, PartyColumn);
                var partyText = IsPartyText(nameCell)
                    ? nameCell
                    : IsPartyText(partyCell)
                        ? partyCell
                        : null;

                if (partyText != null)
                {
                    if (currentProduct == null)
                    {
                        throw new InvalidOperationException(
                            $"Партия «{partyText}» не привязана к материалу " +
                            $"(счёт {currentAccount.Name}, строка Excel {rowIndex + 1}).");
                    }

                    var separatorIndex = partyText.IndexOf(
                        " от ", StringComparison.OrdinalIgnoreCase);

                    if (separatorIndex < 0)
                    {
                        throw new InvalidOperationException(
                            $"Не удалось определить номер и дату партии: «{partyText}» " +
                            $"(строка Excel {rowIndex + 1}).");
                    }

                    var partyName = partyText["Партия".Length..separatorIndex].Trim();
                    var dateText = partyText[(separatorIndex + 4)..].Trim();

                    if (string.IsNullOrWhiteSpace(partyName))
                    {
                        throw new InvalidOperationException(
                            $"Не указан номер партии: «{partyText}» " +
                            $"(строка Excel {rowIndex + 1}).");
                    }

                    if (!DateTime.TryParse(
                            dateText,
                            CultureInfo.GetCultureInfo("ru-RU"),
                            DateTimeStyles.AllowWhiteSpaces,
                            out var partyDate))
                    {
                        throw new InvalidOperationException(
                            $"Некорректная дата партии «{dateText}» " +
                            $"(счёт {currentAccount.Name}, строка Excel {rowIndex + 1}).");
                    }

                    var importedParty = new ImportParty
                    {
                        Name = partyName,
                        Date = NormalizePartyDate(partyDate),
                        Price = RoundMoney(GetCellDecimal(row, PriceColumn)),
                        Count = GetCellDecimal(row, EndingCountColumn),
                        TotalSum = RoundMoney(GetCellDecimal(row, EndingSumColumn))
                    };

                    if (currentProduct.Parties.Any(x =>
                            x.Name == importedParty.Name && x.Date == importedParty.Date))
                    {
                        throw new InvalidOperationException(
                            $"Партия «{partyName} от {dateText}» повторяется у материала " +
                            $"«{currentProduct.Name}» в {currentAccount.Name}.");
                    }

                    currentProduct.Parties.Add(importedParty);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(nameCell))
                    continue;

                // Если строка не начинается с «Партия», это строка материала.
                var unit = GetCellString(row, UnitColumn);
                if (string.IsNullOrWhiteSpace(unit))
                {
                    throw new InvalidOperationException(
                        $"В Excel не указана единица измерения для материала «{nameCell}». " +
                        $"Счёт: {currentAccount.Name}. Строка Excel: {rowIndex + 1}. " +
                        $"Проверьте колонку G «Ед. изм.». ");
                }

                if (currentAccount.Products.Any(x => string.Equals(
                        x.Name, nameCell, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"Материал «{nameCell}» повторяется в {currentAccount.Name}.");
                }

                currentProduct = new ImportProduct
                {
                    Name = nameCell,
                    Unit = unit
                };

                currentAccount.Products.Add(currentProduct);
            }

            // Проверяем, что у каждого материала есть хотя бы одна партия.
            foreach (var account in result)
            {
                foreach (var product in account.Products)
                {
                    if (product.Parties.Count == 0)
                    {
                        throw new InvalidOperationException(
                            $"У материала «{product.Name}» в {account.Name} " +
                            "не найдены партии в Excel.");
                    }
                }
            }

            return result;
        }

        private static decimal ReadGrandTotal(ISheet sheet)
        {
            for (var rowIndex = 0; rowIndex <= sheet.LastRowNum; rowIndex++)
            {
                var row = sheet.GetRow(rowIndex);
                var firstCell = GetCellString(row, 0);

                if (firstCell.StartsWith("ИТОГО", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasCellValue(row, EndingSumColumn))
                    {
                        throw new InvalidOperationException(
                            "В строке ИТОГО не заполнена сумма в колонке «Остаток на конец периода».");
                    }

                    return RoundMoney(GetCellDecimal(row, EndingSumColumn));
                }
            }

            throw new InvalidOperationException("В Excel отсутствует строка ИТОГО.");
        }

        private async Task SyncAccountAsync(
            ImportAccount importedAccount,
            ProductGroupAccountEntity dbAccount,
            string ownerRole,
            CancellationToken cancellationToken)
        {
            var dbProducts = await _ctx.Products
                .Include(x => x.Parties)
                .Include(x => x.Unit)
                .Where(x => x.ProductGroupAccountId == dbAccount.Id
                            && x.OwnerRole == ownerRole)
                .ToListAsync(cancellationToken);

            foreach (var importedProduct in importedAccount.Products)
            {
                var product = dbProducts.SingleOrDefault(x =>
                    string.Equals(x.Name, importedProduct.Name, StringComparison.Ordinal));

                var unit = await GetOrCreateUnitAsync(
                    importedProduct.Unit,
                    cancellationToken);

                if (product == null)
                {
                    product = new ProductEntity
                    {
                        Name = importedProduct.Name,
                        Unit = unit,
                        Account = dbAccount,
                        ProductGroupAccountId = dbAccount.Id,
                        OwnerRole = ownerRole,
                        Parties = new List<PartyEntity>()
                    };

                    if (unit.Id != 0)
                        product.UnitId = unit.Id;

                    await _ctx.Products.AddAsync(product, cancellationToken);
                    dbProducts.Add(product);
                }
                else
                {
                    product.Unit = unit;
                    if (unit.Id != 0)
                        product.UnitId = unit.Id;
                }

                var dbParties = product.Parties?.ToList() ?? new List<PartyEntity>();

                foreach (var importedParty in importedProduct.Parties)
                {
                    var matchingParties = dbParties.Where(x =>
                            x.Name == importedParty.Name
                            && NormalizePartyDate(x.PartyDate) == importedParty.Date)
                        .ToList();

                    if (matchingParties.Count > 1)
                    {
                        throw new InvalidOperationException(
                            $"В базе обнаружены дубли партии «{importedParty.Name}» " +
                            $"от {importedParty.Date:dd.MM.yyyy} у материала «{product.Name}».");
                    }

                    var party = matchingParties.SingleOrDefault();
                    if (party == null)
                    {
                        party = new PartyEntity
                        {
                            Name = importedParty.Name,
                            PartyDate = importedParty.Date,
                            DateCreated = DateTime.Now,
                            Product = product
                        };

                        if (product.Id != 0)
                            party.ProductId = product.Id;

                        await _ctx.Parties.AddAsync(party, cancellationToken);
                        dbParties.Add(party);
                    }

                    // Обновляем все поля, включая сумму независимо от изменения количества.
                    party.PartyDate = importedParty.Date;
                    party.Price = importedParty.Price;
                    party.Count = (double)importedParty.Count;
                    party.TotalSum = importedParty.TotalSum;
                }

                var importedPartyKeys = importedProduct.Parties
                    .Select(GetPartyKey)
                    .ToHashSet(StringComparer.Ordinal);

                var staleParties = dbParties
                    .Where(x => !importedPartyKeys.Contains(GetPartyKey(x)))
                    .ToList();

                if (staleParties.Count > 0)
                    _ctx.Parties.RemoveRange(staleParties);
            }

            var importedProductNames = importedAccount.Products
                .Select(x => x.Name)
                .ToHashSet(StringComparer.Ordinal);

            var staleProducts = dbProducts
                .Where(x => !importedProductNames.Contains(x.Name ?? string.Empty))
                .ToList();

            foreach (var staleProduct in staleProducts)
            {
                if (staleProduct.Parties != null && staleProduct.Parties.Count > 0)
                    _ctx.Parties.RemoveRange(staleProduct.Parties);

                _ctx.Products.Remove(staleProduct);
            }

            await _ctx.SaveChangesAsync(cancellationToken);
        }

        private async Task RemoveRoleMaterialsMissingFromReportAsync(
            IReadOnlyCollection<ImportAccount> importedAccounts,
            string ownerRole,
            CancellationToken cancellationToken)
        {
            var importedAccountNames = importedAccounts
                .Select(x => x.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var roleProducts = await _ctx.Products
                .Include(x => x.Parties)
                .Include(x => x.Account)
                .Where(x => x.OwnerRole == ownerRole)
                .ToListAsync(cancellationToken);

            var staleProducts = roleProducts
                .Where(x => string.IsNullOrWhiteSpace(x.Account?.AccountName)
                            || !importedAccountNames.Contains(x.Account.AccountName))
                .ToList();

            foreach (var staleProduct in staleProducts)
            {
                if (staleProduct.Parties != null && staleProduct.Parties.Count > 0)
                    _ctx.Parties.RemoveRange(staleProduct.Parties);

                _ctx.Products.Remove(staleProduct);
            }

            if (staleProducts.Count > 0)
                await _ctx.SaveChangesAsync(cancellationToken);
        }

        private async Task<UnitEntity> GetOrCreateUnitAsync(
            string unitName,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(unitName))
                throw new InvalidOperationException("У материала в Excel не указана единица измерения.");

            if (_unitsByName.TryGetValue(unitName, out var cachedUnit))
                return cachedUnit;

            var unit = await _ctx.Units.FirstOrDefaultAsync(
                x => x.Name == unitName,
                cancellationToken);

            if (unit == null)
            {
                unit = new UnitEntity { Name = unitName };
                await _ctx.Units.AddAsync(unit, cancellationToken);
            }

            _unitsByName[unitName] = unit;
            return unit;
        }

        private async Task CheckAccountAsync(
            ImportAccount importedAccount,
            IReadOnlyCollection<ImportAccount> allImportedAccounts,
            IReadOnlyDictionary<string, ProductGroupAccountEntity> accountsByName,
            string ownerRole,
            CancellationToken cancellationToken)
        {
            // Включаем текущий счёт и его дочерние счета (например, 10.4 включает 10.4.1).
            var relatedAccounts = allImportedAccounts
                .Where(x => x.Code == importedAccount.Code
                            || x.Code.StartsWith(importedAccount.Code + ".", StringComparison.Ordinal))
                .Where(x => x.Products.Count > 0)
                .ToList();

            var accountIds = relatedAccounts
                .Select(x => accountsByName[x.Name].Id)
                .Distinct()
                .ToList();

            var productIds = await _ctx.Products
                .Where(x => accountIds.Contains(x.ProductGroupAccountId)
                            && x.OwnerRole == ownerRole)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken);

            var parties = _ctx.Parties
                .Where(x => productIds.Contains(x.ProductId));

            var actualCount = await parties
                .SumAsync(x => (decimal)x.Count, cancellationToken);

            var actualSum = await parties
                .SumAsync(x => x.TotalSum, cancellationToken);

            CheckCount(importedAccount.Name, actualCount, importedAccount.ExpectedCount);
            CheckSum(importedAccount.Name, actualSum, importedAccount.ExpectedSum);
        }

        private static void CheckCount(
            string accountName,
            decimal actual,
            decimal expected)
        {
            const decimal tolerance = 0.001m;
            var difference = actual - expected;

            if (Math.Abs(difference) > tolerance)
            {
                throw new InvalidOperationException(
                    $"Счёт {accountName}: расхождение количества. " +
                    $"Excel: {expected:0.###}; БД: {actual:0.###}; разница (БД − Excel): {difference:0.###}.");
            }
        }

        private static void CheckSum(
            string accountName,
            decimal actual,
            decimal expected)
        {
            actual = RoundMoney(actual);
            expected = RoundMoney(expected);
            var difference = actual - expected;

            if (difference != 0m)
            {
                throw new InvalidOperationException(
                    $"Счёт {accountName}: расхождение суммы. " +
                    $"Excel: {expected}; БД: {actual}; разница (БД − Excel): {difference}.");
            }
        }

        private static decimal RoundMoney(decimal value)
            => Math.Round(value, 2, MidpointRounding.AwayFromZero);

        private static decimal ParseDecimal(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return 0m;

            value = value
                .Replace("\u00A0", string.Empty)
                .Replace("\u202F", string.Empty)
                .Replace(" ", string.Empty)
                .Trim();

            // Если присутствуют обе запятые и точки, последний разделитель
            // считается десятичным, другой — разделителем тысяч.
            if (value.Contains(',') && value.Contains('.'))
            {
                if (value.LastIndexOf(',') > value.LastIndexOf('.'))
                    value = value.Replace(".", string.Empty).Replace(',', '.');
                else
                    value = value.Replace(",", string.Empty);
            }
            else
            {
                value = value.Replace(',', '.');
            }

            if (!decimal.TryParse(
                    value,
                    NumberStyles.Number | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out var result))
            {
                throw new InvalidOperationException(
                    $"Не удалось преобразовать значение «{value}» в число.");
            }

            return result;
        }

        private static bool IsPartyText(string value)
            => value.StartsWith("Партия", StringComparison.OrdinalIgnoreCase);

        private static bool HasCellValue(IRow? row, int columnIndex)
        {
            var cell = row?.GetCell(columnIndex);
            if (cell == null || cell.CellType == CellType.Blank)
                return false;

            if (cell.CellType == CellType.String)
                return !string.IsNullOrWhiteSpace(cell.StringCellValue);

            return true;
        }

        private static string GetCellString(IRow? row, int columnIndex)
        {
            var cell = row?.GetCell(columnIndex);
            if (cell == null)
                return string.Empty;

            return cell.CellType switch
            {
                CellType.String => cell.StringCellValue?.Trim() ?? string.Empty,
                CellType.Numeric => DateUtil.IsCellDateFormatted(cell)
                    ? Convert.ToDateTime(cell.DateCellValue)
                        .ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.GetCultureInfo("ru-RU"))
                    : cell.NumericCellValue.ToString(CultureInfo.InvariantCulture),
                CellType.Boolean => cell.BooleanCellValue.ToString(),
                CellType.Formula => GetFormulaString(cell),
                _ => cell.ToString()?.Trim() ?? string.Empty
            };
        }

        private static string GetFormulaString(ICell cell)
        {
            return cell.CachedFormulaResultType switch
            {
                CellType.String => cell.StringCellValue?.Trim() ?? string.Empty,
                CellType.Numeric => cell.NumericCellValue.ToString(CultureInfo.InvariantCulture),
                CellType.Boolean => cell.BooleanCellValue.ToString(),
                _ => string.Empty
            };
        }

        private static decimal GetCellDecimal(IRow? row, int columnIndex)
        {
            var cell = row?.GetCell(columnIndex);
            if (cell == null || cell.CellType == CellType.Blank)
                return 0m;

            if (cell.CellType == CellType.Numeric)
                return ParseNumericCell(cell.NumericCellValue);

            if (cell.CellType == CellType.Formula
                && cell.CachedFormulaResultType == CellType.Numeric)
            {
                return ParseNumericCell(cell.NumericCellValue);
            }

            return ParseDecimal(GetCellString(row, columnIndex));
        }

        private static decimal ParseNumericCell(double value)
        {
            return decimal.Parse(
                value.ToString("G17", CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture);
        }

        private static DateTime NormalizePartyDate(DateTime value)
        {
            // smalldatetime в SQL Server округляет время до минуты.
            var rounded = value.AddSeconds(30);
            return new DateTime(
                rounded.Year,
                rounded.Month,
                rounded.Day,
                rounded.Hour,
                rounded.Minute,
                0);
        }

        private static string GetPartyKey(ImportParty party)
            => $"{party.Name}\u001F{party.Date.Ticks}";

        private static string GetPartyKey(PartyEntity party)
            => $"{party.Name ?? string.Empty}\u001F{NormalizePartyDate(party.PartyDate).Ticks}";

        private sealed class ImportAccount
        {
            public string Name { get; init; } = string.Empty;
            public string Code { get; init; } = string.Empty;
            public decimal ExpectedCount { get; init; }
            public decimal ExpectedSum { get; init; }
            public List<ImportProduct> Products { get; } = new();
        }

        private sealed class ImportProduct
        {
            public string Name { get; init; } = string.Empty;
            public string Unit { get; init; } = string.Empty;
            public List<ImportParty> Parties { get; } = new();
        }

        private sealed class ImportParty
        {
            public string Name { get; init; } = string.Empty;
            public DateTime Date { get; init; }
            public decimal Price { get; init; }
            public decimal Count { get; init; }
            public decimal TotalSum { get; init; }
        }
    }
}
