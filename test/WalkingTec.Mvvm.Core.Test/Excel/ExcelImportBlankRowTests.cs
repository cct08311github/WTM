using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Localization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WalkingTec.Mvvm.Core.Support.FileHandlers;
using WalkingTec.Mvvm.Test.Mock;

namespace WalkingTec.Mvvm.Core.Test.Excel
{
    /// <summary>
    /// #563: the import stopped at the first blank row and silently ignored every row after it, and the row number of an error was a counter
    /// (or always 2) instead of the row of the sheet. Now blank rows are skipped and every error carries the real sheet row.
    /// </summary>
    [TestClass]
    public class ExcelImportBlankRowTests
    {
        private const string ConflictKey = "Sys.ImportRecordMatchedByMultipleRows";

        #region template / import VMs

        private class DocTemplateVM : BaseTemplateVM
        {
            public ExcelPropety Code = ExcelPropety.CreateProperty<ImportSameRecordDoc>(x => x.Code);
            public ExcelPropety Title = ExcelPropety.CreateProperty<ImportSameRecordDoc>(x => x.Title);
        }

        private class DocImportVM : BaseImportVM<DocTemplateVM, ImportSameRecordDoc>
        {
            public override DuplicatedInfo<ImportSameRecordDoc> SetDuplicatedCheck()
                => CreateFieldsInfo(SimpleField(x => x.Code)).AddGroup(SimpleField(x => x.Title));
        }

        // SchoolType is checked cell by cell while the sheet is read
        private class SchoolTemplateVM : BaseTemplateVM
        {
            public ExcelPropety SchoolCode = ExcelPropety.CreateProperty<School>(x => x.SchoolCode);
            public ExcelPropety SchoolName = ExcelPropety.CreateProperty<School>(x => x.SchoolName);
            public ExcelPropety SchoolType = ExcelPropety.CreateProperty<School>(x => x.SchoolType);
            public new ExcelPropety Remark = ExcelPropety.CreateProperty<School>(x => x.Remark);
        }

        private class SchoolImportVM : BaseImportVM<SchoolTemplateVM, School>
        {
        }

        // one school row can be followed by rows that only fill the columns of its majors
        private class SchoolMajorTemplateVM : BaseTemplateVM
        {
            public ExcelPropety SchoolCode = ExcelPropety.CreateProperty<School>(x => x.SchoolCode);
            public ExcelPropety SchoolName = ExcelPropety.CreateProperty<School>(x => x.SchoolName);
            public ExcelPropety MajorCode = ExcelPropety.CreateProperty<School>(x => x.Majors[0].MajorCode);
            public ExcelPropety MajorName = ExcelPropety.CreateProperty<School>(x => x.Majors[0].MajorName);
        }

        private class SchoolMajorImportVM : BaseImportVM<SchoolMajorTemplateVM, School>
        {
        }

        private static ExcelPropety Converted(ExcelPropety property, bool withFormatData)
        {
            if (withFormatData)
            {
                property.FormatData = (value, template) =>
                {
                    var result = new ProcessResult();
                    result.EntityValues.Add(new EntityValue { FieldName = property.FieldName, FieldValue = value?.ToString(), ErrorMsg = value?.ToString() == "bad" ? "cannot convert" : null });
                    return result;
                };
            }
            else
            {
                property.FormatSingleData = (object value, BaseTemplateVM template, out string entityValue, out string errorMsg) =>
                {
                    entityValue = value?.ToString();
                    errorMsg = entityValue == "bad" ? "cannot convert" : null;
                };
            }
            return property;
        }

        private class SingleConversionTemplateVM : BaseTemplateVM
        {
            public ExcelPropety Code = ExcelPropety.CreateProperty<ImportSameRecordDoc>(x => x.Code);
            public ExcelPropety Title = Converted(ExcelPropety.CreateProperty<ImportSameRecordDoc>(x => x.Title), false);
        }

        private class SingleConversionImportVM : BaseImportVM<SingleConversionTemplateVM, ImportSameRecordDoc>
        {
        }

        private class ConversionTemplateVM : BaseTemplateVM
        {
            public ExcelPropety Code = ExcelPropety.CreateProperty<ImportSameRecordDoc>(x => x.Code);
            public ExcelPropety Title = Converted(ExcelPropety.CreateProperty<ImportSameRecordDoc>(x => x.Title), true);
        }

        private class ConversionImportVM : BaseImportVM<ConversionTemplateVM, ImportSameRecordDoc>
        {
        }

        // a downstream override that builds the rows itself and never sets ExcelIndex
        private class OwnTemplateDataImportVM : BaseImportVM<SingleConversionTemplateVM, ImportSameRecordDoc>
        {
            public override void SetTemplateData()
            {
                var row = new SingleConversionTemplateVM();
                row.Code.Value = "001";
                row.Title.Value = "bad";
                TemplateData = new List<SingleConversionTemplateVM> { row };
            }
        }

        private sealed class ImportTestDataContext : DataContext
        {
            public ImportTestDataContext(CS cs) : base(cs.Value, DBTypeEnum.Memory)
            {
            }
        }

        /// <summary>Returns "key|arg0|arg1" so a test sees which key was used and which row number was passed.</summary>
        private sealed class ArgEchoLocalizer : IStringLocalizer
        {
            public LocalizedString this[string name] => new LocalizedString(name, name);

            public LocalizedString this[string name, params object[] arguments] =>
                new LocalizedString(name, arguments == null || arguments.Length == 0 ? name : name + "|" + string.Join("|", arguments));

            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Array.Empty<LocalizedString>();
        }

        #endregion

        #region helpers

        private IStringLocalizer _previousLocalizer;

        [TestInitialize]
        public void InstallLocalizer()
        {
            _previousLocalizer = CoreProgram._localizer;
            CoreProgram._localizer = new ArgEchoLocalizer();
            WtmFileProvider.Init(new Configs(), new GlobalData { AllAssembly = new List<System.Reflection.Assembly> { typeof(WtmFileProvider).Assembly } });
        }

        [TestCleanup]
        public void RestoreLocalizer()
        {
            CoreProgram._localizer = _previousLocalizer;
        }

        private static WTMContext NewWtm(string seed)
        {
            var wtm = MockWtmContext.CreateWtmContext(new DataContext(seed, DBTypeEnum.Memory), "importuser", dataProtection: ImportUploadRef.Provider);
            Moq.Mock.Get(wtm.HttpContext.Request).Setup(x => x.Headers).Returns(new Microsoft.AspNetCore.Http.HeaderDictionary());
            wtm.ConfigInfo.Connections = new List<CS>
            {
                new CS { Key = "default", Value = seed, DbType = DBTypeEnum.Memory, DcConstructor = typeof(ImportTestDataContext).GetConstructor(new[] { typeof(CS) }) },
            };
            return wtm;
        }

        /// <summary>A row to write: Number null leaves the r attribute out, Values null writes a row without any cell.</summary>
        private sealed record SheetRow(uint? Number, params string[] Values)
        {
            /// <summary>Store the texts in the shared string table, as Excel does, instead of inline.</summary>
            public bool Shared { get; init; }
        }

        private static SheetRow At(uint number, params string[] values) => new SheetRow(number, values);

        private static SheetRow Blank(uint number) => new SheetRow(number, null);

        private static byte[] Fill(byte[] template, params SheetRow[] rows)
        {
            var ms = new MemoryStream();
            ms.Write(template, 0, template.Length);
            ms.Position = 0;
            using (var doc = SpreadsheetDocument.Open(ms, true))
            {
                var workbook = doc.WorkbookPart;
                var sheet = workbook.Workbook.GetFirstChild<Sheets>().Elements<Sheet>().OrderBy(s => s.SheetId.Value).First();
                var sheetData = ((WorksheetPart)workbook.GetPartById(sheet.Id)).Worksheet.GetFirstChild<SheetData>();
                foreach (var source in rows)
                {
                    var row = new Row();
                    if (source.Number != null)
                    {
                        row.RowIndex = source.Number.Value;
                    }
                    for (int c = 0; c < (source.Values?.Length ?? 0); c++)
                    {
                        if (source.Values[c] == null)
                        {
                            continue;
                        }
                        var cell = new Cell();
                        if (source.Number != null)
                        {
                            cell.CellReference = OpenXmlHelper.GetColumnLetter(c) + source.Number.Value;
                        }
                        if (source.Shared)
                        {
                            cell.DataType = CellValues.SharedString;
                            cell.CellValue = new CellValue(AddSharedString(workbook, source.Values[c]).ToString());
                        }
                        else
                        {
                            cell.DataType = CellValues.InlineString;
                            cell.InlineString = new InlineString(new Text(source.Values[c]) { Space = SpaceProcessingModeValues.Preserve });
                        }
                        row.AppendChild(cell);
                    }
                    sheetData.AppendChild(row);
                }
                workbook.Workbook.Save();
            }
            return ms.ToArray();
        }

        private static int AddSharedString(WorkbookPart workbook, string text)
        {
            var part = workbook.SharedStringTablePart ?? workbook.AddNewPart<SharedStringTablePart>();
            part.SharedStringTable ??= new SharedStringTable();
            part.SharedStringTable.AppendChild(new SharedStringItem(new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
            return part.SharedStringTable.Elements<SharedStringItem>().Count() - 1;
        }

        private static TVm NewImportVm<TVm>(WTMContext wtm, byte[] xlsx) where TVm : BaseVM, new()
        {
            var vm = new TVm { Wtm = wtm };
            var file = new WtmFileProvider(wtm).Upload("import.xlsx", xlsx.Length, new MemoryStream(xlsx), dc: wtm.DC);
            ImportUploadRef.Apply(wtm, vm, file.GetID().ToString());
            return vm;
        }

        private static DocImportVM DocVm(string seed, params SheetRow[] rows)
            => NewImportVm<DocImportVM>(NewWtm(seed), Fill(new DocImportVM().GenerateTemplate(out _), rows));

        private static List<ErrorMessage> Errors(BaseVM vm) => ((IBaseImport<BaseTemplateVM>)vm).ErrorListVM.EntityList.ToList();

        private static string Describe(BaseVM vm) => string.Join("; ", Errors(vm).Select(x => x.Index + ":" + x.Message));

        private static async Task<bool> Save<TTemplate, TModel>(BaseImportVM<TTemplate, TModel> vm, bool useAsync)
            where TTemplate : BaseTemplateVM, new() where TModel : TopBasePoco, new()
            => useAsync ? await vm.BatchSaveDataAsync() : vm.BatchSaveData();

        private static List<string> StoredCodes(string seed)
        {
            using var dc = new DataContext(seed, DBTypeEnum.Memory);
            return dc.Set<ImportSameRecordDoc>().Select(x => x.Code).OrderBy(x => x).ToList();
        }

        #endregion

        #region blank rows are skipped

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RowsAfterARowWithoutCells_AreSaved(bool useAsync)
        {
            var seed = Guid.NewGuid().ToString();
            var vm = DocVm(seed, At(2, "001", "one"), Blank(3), At(4, "002", "two"));

            Assert.IsTrue(await Save(vm, useAsync), Describe(vm));

            CollectionAssert.AreEqual(new[] { "001", "002" }, StoredCodes(seed));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RowsAfterARowOfEmptyOrBlankTexts_AreSaved(bool useAsync)
        {
            var seed = Guid.NewGuid().ToString();
            var vm = DocVm(seed, At(2, "001", "one"), At(3, "", "  "), At(4, "002", "two"));

            Assert.IsTrue(await Save(vm, useAsync), Describe(vm));

            CollectionAssert.AreEqual(new[] { "001", "002" }, StoredCodes(seed));
        }

        [TestMethod]
        public void ARowOfBlankSharedStrings_IsSkipped()
        {
            var seed = Guid.NewGuid().ToString();
            var vm = DocVm(seed,
                At(2, "001", "one") with { Shared = true },
                At(3, " ", "") with { Shared = true },
                At(4, "002", "two") with { Shared = true });

            Assert.IsTrue(vm.BatchSaveData(), Describe(vm));

            CollectionAssert.AreEqual(new[] { "001", "002" }, StoredCodes(seed));
        }

        [TestMethod]
        public void ManyConsecutiveBlankRows_DoNotEndTheImport()
        {
            var seed = Guid.NewGuid().ToString();
            var rows = new List<SheetRow> { At(2, "001", "one") };
            rows.AddRange(Enumerable.Range(3, 12).Select(x => Blank((uint)x)));
            rows.Add(At(15, "002", "two"));
            var vm = DocVm(seed, rows.ToArray());

            Assert.IsTrue(vm.BatchSaveData(), Describe(vm));

            CollectionAssert.AreEqual(new[] { "001", "002" }, StoredCodes(seed));
            CollectionAssert.AreEqual(new long[] { 2, 15 }, vm.EntityList.Select(x => x.ExcelIndex).ToList());
        }

        [TestMethod]
        public void TrailingBlankRows_AddNothing()
        {
            var seed = Guid.NewGuid().ToString();
            var rows = new List<SheetRow> { At(2, "001", "one"), At(3, "002", "two") };
            rows.AddRange(Enumerable.Range(4, 5000).Select(x => Blank((uint)x)));
            var vm = DocVm(seed, rows.ToArray());

            Assert.IsTrue(vm.BatchSaveData(), Describe(vm));

            Assert.AreEqual(2, vm.EntityList.Count);
            CollectionAssert.AreEqual(new[] { "001", "002" }, StoredCodes(seed));
        }

        [TestMethod]
        public void OnlyBlankRows_ImportNothing()
        {
            var seed = Guid.NewGuid().ToString();
            var vm = DocVm(seed, Blank(2), At(3, "", ""));

            Assert.IsTrue(vm.BatchSaveData(), Describe(vm));

            Assert.AreEqual(0, StoredCodes(seed).Count);
        }

        [TestMethod]
        public void SubTableRowAfterABlankRow_BelongsToThePreviousMainRow()
        {
            var wtm = NewWtm(Guid.NewGuid().ToString());
            var vm = NewImportVm<SchoolMajorImportVM>(wtm, Fill(new SchoolMajorImportVM().GenerateTemplate(out _),
                At(2, "101", "School", "201", "Math"),
                Blank(3),
                At(4, null, null, "202", "Physics")));

            vm.SetEntityList();

            Assert.AreEqual(0, Errors(vm).Count, Describe(vm));
            Assert.AreEqual(1, vm.EntityList.Count);
            CollectionAssert.AreEqual(new[] { "201", "202" }, vm.EntityList[0].Majors.Select(x => x.MajorCode).ToList());
        }

        #endregion

        #region the error row is the row of the sheet

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ErrorAfterABlankRow_HasTheSheetRow_AndNothingIsSaved(bool useAsync)
        {
            var seed = Guid.NewGuid().ToString();
            // Code is required
            var vm = DocVm(seed, At(2, "001", "one"), Blank(3), Blank(4), At(5, null, "no code"));

            Assert.IsFalse(await Save(vm, useAsync));

            CollectionAssert.AreEqual(new long[] { 5 }, Errors(vm).Select(x => x.Index).Distinct().ToList(), Describe(vm));
            Assert.AreEqual(0, StoredCodes(seed).Count);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void InvalidCellAfterAGap_HasTheSheetRow_AlsoInTheErrorFile(bool blankRowIsInTheFile)
        {
            var wtm = NewWtm(Guid.NewGuid().ToString());
            var rows = new List<SheetRow> { At(2, "101", "Good", "公立学校", "ok"), At(4, "102", "Bad", "no such type", "x"), At(5, "103", "Good", "公立学校", "ok") };
            if (blankRowIsInTheFile)
            {
                rows.Insert(1, Blank(3));
            }
            var vm = NewImportVm<SchoolImportVM>(wtm, Fill(new SchoolImportVM().GenerateTemplate(out _), rows.ToArray()));

            Assert.IsFalse(vm.BatchSaveData());
            var error = Errors(vm).Single();
            Assert.AreEqual(4, error.Index);

            var json = vm.GetErrorJson();
            using var stream = new MemoryStream();
            new WtmFileProvider(wtm).GetFile(json.Form["Entity.ErrorFileId"], true, wtm.DC).DataStream.CopyTo(stream);
            using var doc = SpreadsheetDocument.Open(new MemoryStream(stream.ToArray()), false);
            var workbook = doc.WorkbookPart;
            var sheet = workbook.Workbook.GetFirstChild<Sheets>().Elements<Sheet>().OrderBy(s => s.SheetId.Value).First();
            var marked = ((WorksheetPart)workbook.GetPartById(sheet.Id)).Worksheet.GetFirstChild<SheetData>().Elements<Row>()
                .Where(r => r.Elements<Cell>().Any(c => XlsxTestHelper.CellText(c, workbook) == error.Message))
                .Select(r => r.RowIndex.Value).ToList();
            CollectionAssert.AreEqual(new uint[] { 4 }, marked, "the message is written into the invalid row only");
        }

        [TestMethod]
        public void RowsWithoutANumber_AreCountedInOrder()
        {
            var vm = DocVm(Guid.NewGuid().ToString(), new SheetRow(null, "001", "one"), new SheetRow(null, null), new SheetRow(null, "002", "two"));

            vm.SetEntityList();

            Assert.AreEqual(0, Errors(vm).Count, Describe(vm));
            CollectionAssert.AreEqual(new long[] { 2, 4 }, vm.EntityList.Select(x => x.ExcelIndex).ToList());
        }

        [TestMethod]
        public void UnusableRowNumbers_StillGiveUniqueRows()
        {
            var vm = DocVm(Guid.NewGuid().ToString(), At(5, "001", "one"), At(5, "002", "two"), At(3, "003", "three"), At(9, "004", "four"), At(4000000000, "005", "five"));

            vm.SetEntityList();

            Assert.AreEqual(0, Errors(vm).Count, Describe(vm));
            CollectionAssert.AreEqual(new long[] { 5, 6, 7, 9, 10 }, vm.EntityList.Select(x => x.ExcelIndex).ToList());
        }

        [TestMethod]
        public void SingleValueConversionError_HasTheSheetRow()
        {
            var vm = NewImportVm<SingleConversionImportVM>(NewWtm(Guid.NewGuid().ToString()), Fill(new SingleConversionImportVM().GenerateTemplate(out _),
                At(2, "001", "one"), At(3, "002", "two"), Blank(4), At(5, "003", "bad")));

            vm.SetEntityList();

            var error = Errors(vm).Single();
            Assert.AreEqual("cannot convert", error.Message);
            Assert.AreEqual(5, error.Index);
            Assert.AreEqual(5, error.ExcelIndex);
        }

        [TestMethod]
        public void ConversionError_HasTheSheetRow()
        {
            var vm = NewImportVm<ConversionImportVM>(NewWtm(Guid.NewGuid().ToString()), Fill(new ConversionImportVM().GenerateTemplate(out _),
                At(2, "001", "one"), At(3, "002", "bad"), At(4, "003", "bad")));

            vm.SetEntityList();

            CollectionAssert.AreEqual(new long[] { 3, 4 }, Errors(vm).Select(x => x.Index).ToList(), Describe(vm));
        }

        [TestMethod]
        public void ConversionErrorOfRowsBuiltByAnOverride_WithoutARowNumber_StaysARowError()
        {
            var vm = new OwnTemplateDataImportVM { Wtm = NewWtm(Guid.NewGuid().ToString()) };

            vm.SetEntityList();

            // 0 would mean "the whole file is wrong" to GetErrorJson
            Assert.AreEqual(2, Errors(vm).Single().Index);
        }

        [TestMethod]
        public void SameRecordConflictAfterABlankRow_NamesTheSheetRows()
        {
            var seed = Guid.NewGuid().ToString();
            using (var dc = new DataContext(seed, DBTypeEnum.Memory))
            {
                dc.Set<ImportSameRecordDoc>().Add(new ImportSameRecordDoc { Code = "001", Title = "t1" });
                dc.SaveChanges();
            }
            // row 4 matches the record by code, row 6 by title
            var vm = DocVm(seed, At(2, "900", "other"), Blank(3), At(4, "001", "new title"), Blank(5), At(6, "002", "t1"));

            Assert.IsFalse(vm.BatchSaveData());

            var error = Errors(vm).Single();
            Assert.AreEqual(6, error.Index);
            Assert.AreEqual(ConflictKey + "|4", error.Message);
        }

        #endregion
    }
}
