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
using Spire.Xls;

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
        private const int ProductNameColumn = 1;
        private const int PriceColumn = 5;
        private const int UnitColumn = 6;
        private const int EndingCountColumn = 13;
        private const int EndingSumColumn = 14;

        private readonly DocMangerContext _ctx;
        private readonly ICurrentUserRole _currentUserRole;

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

            // Сначала полностью читаем и проверяем структуру Excel.
            // До начала транзакции база данных не изменяется.
            var workbook = new Workbook();
            using (var stream = request.File.OpenReadStream())
            {
                workbook.LoadFromStream(stream);
            }

            var sheet = workbook.Worksheets[0];
            var importedAccounts = ReadExcel(sheet);
            var expectedTotalSum = ReadGrandTotal(sheet);

            if (importedAccounts.Count == 0)
                throw new InvalidOperationException("В Excel не найдены строки «По счету ...».");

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

                        await _ctx.SaveChangesAsync(cancellationToken);
                    }

                    accountsByName.Add(importedAccount.Name, dbAccount);
                }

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
                await transaction.RollbackAsync(CancellationToken.None);
                throw new InvalidOperationException(
                    $"Импорт отменён. Все изменения базы данных откачены. Причина: {ex.Message}",
                    ex);
            }
        }

        private static List<ImportAccount> ReadExcel(Worksheet sheet)
        {
            var result = new List<ImportAccount>();
            ImportAccount? currentAccount = null;
            ImportProduct? currentProduct = null;

            for (var rowIndex = 0; rowIndex < sheet.Rows.Length; rowIndex++)
            {
                var row = sheet.Rows[rowIndex];
                var firstCell = GetCellText(row, 0);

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
                        ExpectedCount = ParseDecimal(GetCellText(row, EndingCountColumn)),
                        ExpectedSum = ParseDecimal(GetCellText(row, EndingSumColumn))
                    };

                    result.Add(currentAccount);
                    currentProduct = null;
                    continue;
                }

                if (currentAccount == null)
                    continue;

                // ВАЖНО: и материал, и партия находятся в колонке B (индекс 1).
                // Поэтому сначала распознаём партию, а уже потом материал.
                var nameCell = GetCellText(row, ProductNameColumn);
                if (string.IsNullOrWhiteSpace(nameCell))
                    continue;

                if (nameCell.StartsWith("Партия", StringComparison.OrdinalIgnoreCase))
                {
                    if (currentProduct == null)
                    {
                        throw new InvalidOperationException(
                            $"Партия «{nameCell}» не привязана к материалу " +
                            $"(счёт {currentAccount.Name}, строка Excel {rowIndex + 1}).");
                    }

                    var separatorIndex = nameCell.IndexOf(
                        " от ", StringComparison.OrdinalIgnoreCase);

                    if (separatorIndex < 0)
                    {
                        throw new InvalidOperationException(
                            $"Не удалось определить номер и дату партии: «{nameCell}» " +
                            $"(строка Excel {rowIndex + 1}).");
                    }

                    var partyName = nameCell["Партия".Length..separatorIndex].Trim();
                    var dateText = nameCell[(separatorIndex + 4)..].Trim();

                    if (string.IsNullOrWhiteSpace(partyName))
                    {
                        throw new InvalidOperationException(
                            $"Не указан номер партии: «{nameCell}» " +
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
                        Date = partyDate,
                        Price = ParseDecimal(GetCellText(row, PriceColumn)),
                        Count = ParseDecimal(GetCellText(row, EndingCountColumn)),
                        TotalSum = ParseDecimal(GetCellText(row, EndingSumColumn))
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

                // Если строка не начинается с «Партия», это строка материала.
                var unit = GetCellText(row, UnitColumn);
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

        private static decimal ReadGrandTotal(Worksheet sheet)
        {
            for (var rowIndex = 0; rowIndex < sheet.Rows.Length; rowIndex++)
            {
                var row = sheet.Rows[rowIndex];
                var firstCell = GetCellText(row, 0);

                if (firstCell.StartsWith("ИТОГО", StringComparison.OrdinalIgnoreCase))
                {
                    var value = GetCellText(row, EndingSumColumn);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        throw new InvalidOperationException(
                            "В строке ИТОГО не заполнена сумма в колонке «Остаток на конец периода».");
                    }

                    return ParseDecimal(value);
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
                        UnitId = unit.Id,
                        Account = dbAccount,
                        ProductGroupAccountId = dbAccount.Id,
                        OwnerRole = ownerRole,
                        Parties = new List<PartyEntity>()
                    };

                    await _ctx.Products.AddAsync(product, cancellationToken);
                    await _ctx.SaveChangesAsync(cancellationToken);
                    dbProducts.Add(product);
                }
                else
                {
                    product.Unit = unit;
                    product.UnitId = unit.Id;
                }

                var dbParties = product.Parties?.ToList() ?? new List<PartyEntity>();

                foreach (var importedParty in importedProduct.Parties)
                {
                    var matchingParties = dbParties.Where(x =>
                            x.Name == importedParty.Name && x.PartyDate == importedParty.Date)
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
                            Product = product,
                            ProductId = product.Id
                        };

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

        private async Task<UnitEntity> GetOrCreateUnitAsync(
            string unitName,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(unitName))
                throw new InvalidOperationException("У материала в Excel не указана единица измерения.");

            var unit = await _ctx.Units.FirstOrDefaultAsync(
                x => x.Name == unitName,
                cancellationToken);

            if (unit != null)
                return unit;

            unit = new UnitEntity { Name = unitName };
            await _ctx.Units.AddAsync(unit, cancellationToken);
            await _ctx.SaveChangesAsync(cancellationToken);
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
            const decimal tolerance = 0.00001m;
            var difference = actual - expected;

            if (Math.Abs(difference) > tolerance)
            {
                throw new InvalidOperationException(
                    $"Счёт {accountName}: расхождение количества. " +
                    $"Excel: {expected}; БД: {actual}; разница (БД − Excel): {difference}.");
            }
        }

        private static void CheckSum(
            string accountName,
            decimal actual,
            decimal expected)
        {
            var difference = actual - expected;

            if (difference != 0m)
            {
                throw new InvalidOperationException(
                    $"Счёт {accountName}: расхождение суммы. " +
                    $"Excel: {expected}; БД: {actual}; разница (БД − Excel): {difference}.");
            }
        }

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

        private static string GetCellText(Spire.Xls.CellRange row, int columnIndex)
        {
            try
            {
                return row.CellList[columnIndex].Text?.Trim() ?? string.Empty;
            }
            catch (IndexOutOfRangeException)
            {
                return string.Empty;
            }
            catch (ArgumentOutOfRangeException)
            {
                return string.Empty;
            }
        }

        private static string GetPartyKey(ImportParty party)
            => $"{party.Name}\u001F{party.Date.Ticks}";

        private static string GetPartyKey(PartyEntity party)
            => $"{party.Name ?? string.Empty}\u001F{party.PartyDate.Ticks}";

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
