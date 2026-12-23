using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WalkingTec.Mvvm.Core.Extensions;
using WalkingTec.Mvvm.Core.Support.FileHandlers;

namespace WalkingTec.Mvvm.Core
{
    /// <summary>
    /// 导入接口
    /// </summary>
    /// <typeparam name="T">导入模版类</typeparam>
    public interface IBaseImport<out T> where T : BaseTemplateVM
    {
        T Template { get; }
        byte[] GenerateTemplate(out string displayName);
        void SetParms(Dictionary<string, string> parms);
        TemplateErrorListVM ErrorListVM { get; set; }
    }

    /// <summary>
    /// 导入基类，Excel导入的类应继承本类
    /// </summary>
    /// <typeparam name="T">导入模版类</typeparam>
    /// <typeparam name="P">导入的Model类</typeparam>
    public class BaseImportVM<T, P> : BaseVM, IBaseImport<T>
        where T : BaseTemplateVM, new()
        where P : TopBasePoco, new()
    {
        #region 字段、属性
        /// <summary>
        /// 上传文件的Id，方便导入等操作中进行绑定，这类操作需要上传文件但不需要记录在数据库中，所以Model层中没有文件Id的字段
        /// </summary>
        [Display(Name = "UploadFile")]
        public string UploadFileId { get; set; }

        /// <summary>
        /// The reference that the upload endpoints give to the user who uploaded the file (<c>ImportRef</c> in the answer of the upload,
        /// <see cref="FilePurpose.Import"/>): bound to the user, the tenant and the file, and short-lived. The import reads and deletes the file named
        /// by <see cref="UploadFileId"/> only with a valid one (<c>FileEndpoints:Mode=Legacy</c> skips the check). The LayUI upload control and the
        /// single page application import component carry it; code that creates the view model itself sets it from
        /// <see cref="WTMContext.CreateFileReference(string, FilePurpose, string)"/>.
        /// </summary>
        public string UploadFileRef { get; set; }

        /// <summary>The file of the import may be shown with references only when the request proves that this user uploaded it.</summary>
        public override bool MayShowFileReferences(Guid fileId)
        {
            if (Wtm == null || Wtm.FileLinkProofSkipped || ValidFileLinkReferences().ContainsKey(fileId))
            {
                return true;
            }
            // a form shown again names the file of the import by UploadFileId: it counts when the import reference of this user covers it
            return Guid.TryParse(UploadFileId, out var uploaded) && uploaded == fileId && IsUploadFileAuthorized();
        }

        /// <summary>True when this user may use <see cref="UploadFileId"/> as the upload of this import.</summary>
        private bool IsUploadFileAuthorized()
        {
            return Wtm != null && Wtm.AuthorizeImportFile(UploadFileId, UploadFileRef).Allowed;
        }

        /// <summary>
        /// 下载模板显示名称
        /// </summary>
        [JsonIgnore]
        public string FileDisplayName { get; set; }

        /// <summary>
        /// 错误列表
        /// </summary>
        [JsonIgnore]
        public TemplateErrorListVM ErrorListVM { get; set; }

        /// <summary>
        /// 是否验证模板类型（当其他系统模板导入到某模块时可设置为False）
        /// </summary>
        [JsonIgnore]
        public bool ValidityTemplateType { get; set; }

        /// <summary>
        /// 下载模版页面的参数
        /// </summary>
        [JsonIgnore]
        public Dictionary<string, string> Parms { get; set; }

        protected List<T> TemplateData;

        /// <summary>
        /// 要导入的Model列表
        /// </summary>
        [JsonIgnore]
        public List<P> EntityList { get; set; }

        /// <summary>
        /// 模版
        /// </summary>
        [JsonIgnore]
        public T Template { get; set; }

        /// <summary>
        /// Model数据是否已被赋值
        /// </summary>
        protected bool isEntityListSet = false;

        /// <summary>
        /// 声明文件流
        /// </summary>
        protected byte[] excelData;

        /// <summary>
        /// 唯一性验证
        /// </summary>
        protected DuplicatedInfo<P> finalInfo;

        /// <summary>
        /// 是否存在主子表
        /// </summary>
        protected bool HasSubTable { get; set; }

        /// <summary>
        /// 保留属性，不再影响导入行为：旧的 bulk 导入实现已移除，数据始终通过 DC 保存
        /// </summary>
        public bool UseBulkSave { get; set; }

        /// <summary>
        /// 是否覆盖已有数据
        /// </summary>
        public bool IsOverWriteExistData { get; set; } = true;
        #endregion

        #region 构造函数
        public BaseImportVM()
        {
            ErrorListVM = new TemplateErrorListVM();
            ValidityTemplateType = true;
            Template = new T();
        }
        #endregion

        #region  生成excel
        /// <summary>
        /// 生成模版
        /// </summary>
        /// <param name="displayName">模版文件名</param>
        /// <returns>生成的模版</returns>
        public virtual byte[] GenerateTemplate(out string displayName)
        {
            return Template.GenerateTemplate(out displayName);
        }
        #endregion

        #region 设置参数值
        /// <summary>
        /// 设置模版参数
        /// </summary>
        /// <param name="parms">参数</param>
        public void SetParms(Dictionary<string, string> parms)
        {
            Template.Parms = parms;
        }
        #endregion

        ///

        /// <summary>
        /// 设置数据唯一性验证，子类中如果需要数据唯一性验证，应重写此方法
        /// </summary>
        /// <returns>
        public virtual DuplicatedInfo<P> SetDuplicatedCheck()
        {
            return null;
        }

        /// <summary>
        /// 获取上传的结果值
        /// </summary>
        public virtual void SetEntityList()
        {
            if (!isEntityListSet)
            {
                EntityList = new List<P>();

                //初始化上传的模板数据
                SetTemplateData();

                //如果模板中有错误，直接返回
                if (ErrorListVM.EntityList.Count > 0)
                {
                    return;
                }

                //对EntityList赋值
                SetEntityData();

                //允许子类修改EntityList
                SetCustomEntityData();

                //设置标识为初始化
                isEntityListSet = true;
            }
        }

        /// <summary>
        /// EntityList 填充完毕后调用，子类可重写此方法对 EntityList 进行自定义修改
        /// </summary>
        protected virtual void SetCustomEntityData()
        {
        }

        /// <summary>
        /// 获取上传模板中填写的数据，包含了对模板正确性的验证
        /// </summary>
        public virtual void SetTemplateData()
        {
            if (TemplateData != null && TemplateData.Count > 0)
            {
                return;
            }

            try
            {
                TemplateData = new List<T>();

                ///
                if (UploadFileId == null)
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.PleaseUploadTemplate"] });
                    return;
                }
                Models.IWtmFile file = null;
                if (Wtm.ServiceProvider != null && IsUploadFileAuthorized())
                {
                    var fp = Wtm.ServiceProvider.GetRequiredService<WtmFileProvider>();
                    file = fp.GetFile(UploadFileId, true, Wtm.CreateDC(false));
                }
                if (file == null)
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.WrongTemplate"] });
                    return;
                }

                byte[] fileBytes;
                using (var ms = new MemoryStream())
                {
                    file.DataStream.CopyTo(ms);
                    fileBytes = ms.ToArray();
                }
                file.DataStream.Dispose();
                excelData = fileBytes;

                Template.InitExcelData();
                Template.InitCustomFormat();

                using (var doc = SpreadsheetDocument.Open(new MemoryStream(fileBytes), false))
                {
                    var workbookPart = doc.WorkbookPart;
                    if (workbookPart?.Workbook == null) return;
                    var sheetsElement = workbookPart.Workbook.GetFirstChild<Sheets>();
                    if (sheetsElement == null) return;
                    var sheets = sheetsElement.Elements<Sheet>()
                        .OrderBy(s => s.SheetId?.Value ?? 0).ToList();

                    // read previous template format
                    if (sheets.Count >= 2)
                    {
                        var markerPart = (WorksheetPart)workbookPart.GetPartById(sheets[1].Id);
                        var markerSheet = markerPart.Worksheet.GetFirstChild<SheetData>();
                        var markerRow = markerSheet.Elements<Row>().FirstOrDefault();
                        if (markerRow != null)
                        {
                            // 查找 C1 单元格，按引用精确查找
                            Cell markerCell = markerRow.Elements<Cell>()
                                .FirstOrDefault(c => c.CellReference?.Value == "C1");
                            string TemplateHiddenName = GetCellTextValue(markerCell, workbookPart);
                            if (ValidityTemplateType && (string.IsNullOrEmpty(TemplateHiddenName) || !TemplateHiddenName.Equals(typeof(T).Name)))
                            {
                                ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.WrongTemplate"] });
                                return;
                            }
                        }
                    }

                    ///
                    if (sheets.Count == 0) return;
                    var dataPart = (WorksheetPart)workbookPart.GetPartById(sheets[0].Id);
                    var dataSheet = dataPart.Worksheet.GetFirstChild<SheetData>();
                    var allRows = dataSheet.Elements<Row>().ToList();
                    if (allRows.Count == 0) return;

                    var headerRow = allRows[0];
                    int headerCellCount = headerRow.Elements<Cell>().Count();

                    ///
                    List<ExcelPropety> ListTemplateProptetys = new List<ExcelPropety>();
                    var ListPropetys = Template.GetType().GetFields().Where(x => x.FieldType == typeof(ExcelPropety)).ToList();
                    for (int i = 0; i < ListPropetys.Count(); i++)
                    {
                        ExcelPropety ep = (ExcelPropety)ListPropetys[i].GetValue(Template);
                        ListTemplateProptetys.Add(ep);
                    }

                    ///
                    var dynamicColumn = ListTemplateProptetys.Where(x => x.DataType == ColumnDataType.Dynamic).FirstOrDefault();
                    int columnCount = dynamicColumn == null ? ListTemplateProptetys.Count : (ListTemplateProptetys.Count + dynamicColumn.DynamicColumns.Count - 1);
                    if (columnCount != headerCellCount)
                    {
                        ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.WrongTemplate"] });
                        return;
                    }

                    ///
                    int pIndex = 0;
                    HasSubTable = false;
                    for (int i = 0; i < headerCellCount; i++)
                    {
                        HasSubTable = ListTemplateProptetys[pIndex].SubTableType != null ? true : HasSubTable;
                        pIndex++;
                    }

                    ///
                    if (HasSubTable)
                    {
                        for (int i = 0; i < headerCellCount; i++)
                        {
                            ListTemplateProptetys[i].IsNullAble = ListTemplateProptetys[i].SubTableType == null ? true : ListTemplateProptetys[i].IsNullAble;
                        }
                    }

                    ///
                    var sharedStrings = ReadSharedStrings(workbookPart);
                    // 行号取工作表的实际行号：错误信息、ExcelIndex 与错误文件都以它定位
                    int rowIndex = GetSheetRowNumber(headerRow, 0);
                    for (int r = 1; r < allRows.Count; r++)
                    {
                        var row = allRows[r];
                        rowIndex = GetSheetRowNumber(row, rowIndex);
                        // Excel omits blank cells from the XML, so cells must be placed by their column reference, not by list position
                        var cells = MapCellsByColumn(row.Elements<Cell>());

                        // 空白行只略过，后面的数据照常读取（#563）
                        if (IsEmptyRowOpenXml(cells, columnCount, workbookPart, sharedStrings))
                        {
                            continue;
                        }

                        T result = new T();
                        pIndex = 0;
                        for (int i = 0; i < columnCount; i++)
                        {
                            cells.TryGetValue(i, out Cell currentCell);
                            string value = GetImportCellValue(currentCell, workbookPart, sharedStrings, ListTemplateProptetys[pIndex]);
                            ExcelPropety excelPropety = CopyExcelPropety(ListTemplateProptetys[pIndex]);

                            if (excelPropety.DataType == ColumnDataType.Text)
                            {
                                value = GetCellFormulaValueOpenXml(currentCell, value);
                            }

                            if (excelPropety.DataType == ColumnDataType.Dynamic)
                            {
                                int dynamicColCount = excelPropety.DynamicColumns.Count();
                                for (int dynamicColIndex = 0; dynamicColIndex < dynamicColCount; dynamicColIndex++)
                                {
                                    cells.TryGetValue(i + dynamicColIndex, out Cell dynamicCell);
                                    string dv = GetImportCellValue(dynamicCell, workbookPart, sharedStrings, excelPropety.DynamicColumns[dynamicColIndex]);
                                    excelPropety.DynamicColumns[dynamicColIndex].ValueValidity(dv, ErrorListVM.EntityList, rowIndex);
                                }
                                i = i + dynamicColCount - 1;
                            }
                            else
                            {
                                excelPropety.ValueValidity(value, ErrorListVM.EntityList, rowIndex);
                            }

                            //如果没有错误，进行赋值
                            if (ErrorListVM.EntityList.Count == 0)
                            {
                                var pts = ListPropetys[pIndex];
                                pts.SetValue(result, excelPropety);
                            }

                            pIndex++;
                        }
                        result.ExcelIndex = rowIndex;
                        TemplateData.Add(result);
                    }
                }
                return;
            }
            catch
            {
                ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.WrongTemplate"] });
            }
        }

        ///
        /// <summary>
///
        /// </summary>
        public static string GetCellTextValue(Cell cell, WorkbookPart workbookPart = null)
        {
            if (cell == null) return "";

            // Handle inline string
            if (cell.DataType?.Value == CellValues.InlineString && cell.InlineString != null)
            {
                return cell.InlineString.Text?.Text ?? "";
            }

            // Handle shared string — resolve via SharedStringTable
            if (cell.DataType?.Value == CellValues.SharedString && cell.CellValue != null)
            {
                int idx;
                if (int.TryParse(cell.CellValue.Text, out idx) && workbookPart != null)
                {
                    var sst = workbookPart.GetPartsOfType<SharedStringTablePart>().FirstOrDefault();
                    if (sst != null)
                    {
                        var items = sst.SharedStringTable.Elements<SharedStringItem>().ToList();
                        if (idx >= 0 && idx < items.Count)
                        {
                            return items[idx].InnerText ?? "";
                        }
                    }
                }
                return cell.CellValue.Text;
            }

            // Handle formula cached value
            if (cell.CellFormula != null && cell.CellValue != null)
            {
                return cell.CellValue.Text;
            }

            // Handle plain CellValue
            if (cell.CellValue != null)
            {
                return cell.CellValue.Text;
            }

            // Last resort: try inner text or InlineString without DataType
            if (cell.InlineString != null)
            {
                return cell.InlineString.Text?.Text ?? "";
            }
            if (!string.IsNullOrEmpty(cell.InnerText))
            {
                return cell.InnerText;
            }

            return "";
        }

        /// <summary>
        /// 一次读出共用字符串表，整个导入只读一次；没有共用字符串表时返回 null
        /// </summary>
        private static IReadOnlyList<string> ReadSharedStrings(WorkbookPart workbookPart)
        {
            return workbookPart.GetPartsOfType<SharedStringTablePart>().FirstOrDefault()?.SharedStringTable?
                .Elements<SharedStringItem>().Select(x => x.InnerText ?? "").ToList();
        }

        /// <summary>
        /// 与 <see cref="GetCellTextValue"/> 结果相同，但共用字符串取自已读出的列表，不为每个单元格重读整张表
        /// </summary>
        private static string ReadCellText(Cell cell, WorkbookPart workbookPart, IReadOnlyList<string> sharedStrings)
        {
            if (sharedStrings != null && cell?.DataType?.Value == CellValues.SharedString
                && int.TryParse(cell.CellValue?.Text, out int index) && index >= 0 && index < sharedStrings.Count)
            {
                return sharedStrings[index];
            }
            return GetCellTextValue(cell, workbookPart);
        }

        /// <summary>
        /// 工作表的实际行号（标题行为第 1 行）。文件没有写行号、或行号没有递增时，取上一行的行号加 1，保证每一行的行号不重复
        /// </summary>
        private static int GetSheetRowNumber(Row row, int previous)
        {
            const int maxSheetRow = 1048576;
            var number = row.RowIndex;
            return number != null && number.HasValue && number.Value > previous && number.Value <= maxSheetRow ? (int)number.Value : previous + 1;
        }

        /// <summary>
        /// 读取导入单元格的文本值。仅当列是 Date／DateTime、单元格是数值型且套用了日期格式时，
        /// 把 Excel 日期序列值转换为 yyyy-MM-dd HH:mm:ss（invariant）；其余情况与 <see cref="GetCellTextValue"/> 相同。
        /// </summary>
        private static string GetImportCellValue(Cell cell, WorkbookPart workbookPart, IReadOnlyList<string> sharedStrings, ExcelPropety property)
        {
            string value = ReadCellText(cell, workbookPart, sharedStrings);
            if (cell == null || property == null) return value;
            if (property.DataType != ColumnDataType.Date && property.DataType != ColumnDataType.DateTime) return value;

            var cellType = cell.DataType?.Value;
            if (cellType != null && cellType != CellValues.Number) return value;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double serial)) return value;
            if (serial < 0 || !OpenXmlHelper.IsDateFormattedCell(cell, workbookPart)) return value;

            try
            {
                // 1904 日期系统（Mac 旧版 Excel）的起点比 1900 系统晚 1462 天
                if (workbookPart.Workbook?.WorkbookProperties?.Date1904?.Value == true)
                {
                    serial += 1462;
                }
                return DateTime.FromOADate(serial).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch (ArgumentException)
            {
                // 超出日期范围：保持原值，交给 ValueValidity 报格式错误
                return value;
            }
        }

        public string GetCellFormulaValueOpenXml(Cell cell, string Value)
        {
            if (cell == null) return Value;
            if (!string.IsNullOrEmpty(Value) && Value.IndexOf("=") == 0)
            {
                #region
                if (cell.CellValue != null)
                {
                    return cell.CellValue.Text;
                }
            }
            return Value;
        }

        /// <summary>
        /// 按列索引（从 0 开始）索引一行中的单元格。列取自 CellReference；
        /// 没有 CellReference 的单元格（部分第三方工具写出的文件）按 Excel 规则顺延为上一个单元格的下一列。
        /// </summary>
        private static Dictionary<int, Cell> MapCellsByColumn(IEnumerable<Cell> cells)
        {
            var map = new Dictionary<int, Cell>();
            int next = 0;
            foreach (var cell in cells)
            {
                int col = OpenXmlHelper.GetColumnIndex(cell.CellReference?.Value);
                if (col < 0) col = next;
                map.TryAdd(col, cell);
                next = col + 1;
            }
            return map;
        }

        private static bool IsEmptyRowOpenXml(Dictionary<int, Cell> cells, int colCount, WorkbookPart workbookPart, IReadOnlyList<string> sharedStrings)
        {
            if (cells == null || cells.Count == 0) return true;
            for (int i = 0; i < colCount; i++)
            {
                if (!cells.TryGetValue(i, out Cell cell)) continue;
                string val = ReadCellText(cell, workbookPart, sharedStrings);
                if (!string.IsNullOrEmpty(val?.Trim())) return false;
            }
            return true;
        }
        #endregion

        /// <summary>
        /// 根据模板中的数据，填写导入类的集合中
        /// </summary>
        public virtual void SetEntityData()
        {
            //反射出类中所有属性字段 P是Model层定义的类
            var pros = typeof(P).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            //反射出模板类中的所有属性字段 T是模板类，ExcelProperty 是自定义的Excel属性类
            List<FieldInfo> ListExcelFields = typeof(T).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Where(x => x.FieldType == typeof(ExcelPropety)).ToList();

            //循环Excel中的数据
            foreach (var item in TemplateData)
            {
                // 子类覆写 SetTemplateData 而没有设置 ExcelIndex 时沿用原本的第 2 行：0 代表整个文件的错误
                int rowIndex = item.ExcelIndex > 0 ? (int)item.ExcelIndex : 2;
                bool isMainData = false;

                //主表信息
                Dictionary<string, ExcelPropety> ParentEntity = new Dictionary<string, ExcelPropety>();
                string ParentEntityValues = string.Empty;

                //子表信息
                Dictionary<Type, List<FieldInfo>> ChildrenEntity = new Dictionary<Type, List<FieldInfo>>();
                Dictionary<Type, string> ChildrenEntityDic = new Dictionary<Type, string>();

                //循环TemplateVM中定义的所有的列，区分出主子表
                foreach (var ExcelField in ListExcelFields)
                {
                    //获取本列的ExcelProperty的值
                    if (typeof(T).GetField(ExcelField.Name).GetValue(item) is ExcelPropety ep)
                    {
                        //如果是子表的字段
                        if (ep.SubTableType != null)
                        {
                            //保存子表字段信息稍后处理
                            if (!ChildrenEntity.ContainsKey(ep.SubTableType))
                            {
                                ChildrenEntity[ep.SubTableType] = new List<FieldInfo>();
                            }
                            ChildrenEntity[ep.SubTableType].Add(ExcelField);
                        }
                        else
                        {
                            //保存子表字段信息稍后处理
                            ParentEntity.Add(ep.FieldName, ep);
                            ParentEntityValues += ep.Value;
                        }
                    }
                }

                //子表信息是否为空
                foreach (var sub in ChildrenEntity)
                {
                    string subVal = string.Empty;
                    foreach (var field in sub.Value)
                    {
                        ExcelPropety ep = typeof(T).GetField(field.Name).GetValue(item) as ExcelPropety;
                        subVal += ep.Value;
                    }
                    ChildrenEntityDic.Add(sub.Key, subVal);
                }

                P entity = null;

                //说明主表信息为空
                if (string.IsNullOrEmpty(ParentEntityValues))
                {
                    entity = EntityList.LastOrDefault();
                }
                else
                {
                    //初始化一个新的Entity
                    entity = new P();
                    isMainData = true;

                    //给主表赋值
                    foreach (var mep in ParentEntity)
                    {
                        SetEntityFieldValue(entity, mep.Value, rowIndex, mep.Key, item);
                    }
                    if (typeof(ITenant).IsAssignableFrom(entity.GetType()))
                    {
                        ITenant ent = entity as ITenant;
                        ent.TenantCode = LoginUserInfo?.CurrentTenant;
                    }

                }

                //给子表赋值
                foreach (var sub in ChildrenEntity)
                {
                    //循环Entity的所有属性，找到List<SubTableType>类型的字段
                    foreach (var pro in pros)
                    {
                        if (pro.PropertyType.IsGenericType)
                        {
                            var gtype = pro.PropertyType.GetGenericArguments()[0];
                            if (gtype == sub.Key)
                            {
                                //子表
                                var subList = entity.GetType().GetSingleProperty(pro.Name).GetValue(entity);
                                string fk = DC.GetFKName<P>(pro.Name);

                                //如果子表不为空
                                if (!string.IsNullOrEmpty(ChildrenEntityDic.Where(x => x.Key == sub.Key).FirstOrDefault().Value))
                                {
                                    IList list = null;
                                    if (subList == null)
                                    {
                                        //初始化List<SubTableType>
                                        list = typeof(List<>).MakeGenericType(gtype).GetConstructor(Type.EmptyTypes).Invoke(null) as IList;
                                    }
                                    else
                                    {
                                        list = subList as IList;
                                    }

                                    //初始化一个SubTableType
                                    var SubTypeEntity = gtype.GetConstructor(System.Type.EmptyTypes).Invoke(null);

                                    //给SubTableType中和本ExcelProperty同名的字段赋值
                                    foreach (var field in sub.Value)
                                    {
                                        ExcelPropety ep = typeof(T).GetField(field.Name).GetValue(item) as ExcelPropety;
                                        SetEntityFieldValue(SubTypeEntity, ep, rowIndex, ep.FieldName, item);
                                    }

                                    if (string.IsNullOrEmpty(fk) == false)
                                    {
                                        PropertyHelper.SetPropertyValue(SubTypeEntity, fk, entity.GetID());
                                    }

                                    if (typeof(IBasePoco).IsAssignableFrom(SubTypeEntity.GetType()))
                                    {
                                        (SubTypeEntity as IBasePoco).CreateTime = DateTime.Now;
                                        (SubTypeEntity as IBasePoco).CreateBy = LoginUserInfo?.ITCode;
                                    }
                                    if (typeof(ITenant).IsAssignableFrom(SubTypeEntity.GetType()))
                                    {
                                        ITenant ent = SubTypeEntity as ITenant;
                                        ent.TenantCode = LoginUserInfo?.CurrentTenant;
                                    }

                                    //var context = new ValidationContext(SubTypeEntity);
                                    //var validationResults = new List<ValidationResult>();
                                    //TryValidateObject(SubTypeEntity, context, validationResults);
                                    //if (validationResults.Count == 0)
                                    //{
                                    //将付好值得SubTableType实例添加到List中
                                    list.Add(SubTypeEntity);

                                    PropertyHelper.SetPropertyValue(entity, pro.Name, list);
                                    //}
                                    //else
                                    //{
                                    //    ErrorListVM.EntityList.Add(new ErrorMessage { Message = validationResults.FirstOrDefault()?.ErrorMessage ?? "Error", ExcelIndex = item.ExcelIndex });
                                    //    break;
                                    //}

                                }
                                break;
                            }
                        }
                    }

                }
                entity.ExcelIndex = item.ExcelIndex;
                if (isMainData)
                {
                    EntityList.Add(entity);
                }
            }
        }

        /// <summary>
        /// 进行上传中的错误验证
        /// </summary>
        public virtual void SetValidateCheck()
        {
            //找到对应的BaseCRUDVM，并初始化
            var vms = this.GetType().Assembly.GetExportedTypes().Where(x => x.IsSubclassOf(typeof(BaseCRUDVM<P>))).ToList();
            var vmtype = vms.Where(x => x.Name.ToLower() == typeof(P).Name.ToLower() + "vm").FirstOrDefault();
            if (vmtype == null)
            {
                vmtype = vms.FirstOrDefault();
            }

            IBaseCRUDVM<P> vm = null;
            DuplicatedInfo<P> dinfo = null;
            if (vmtype != null)
            {
                vm = vmtype.GetConstructor(System.Type.EmptyTypes).Invoke(null) as IBaseCRUDVM<P>;
                vm.CopyContext(this);
                dinfo = (vm as dynamic).SetDuplicatedCheck();
            }
            var cinfo = this.SetDuplicatedCheck();
            finalInfo = new DuplicatedInfo<P>
            {
                Groups = new List<DuplicatedGroup<P>>()
            };
            if (cinfo != null)
            {
                foreach (var item in cinfo?.Groups)
                {
                    finalInfo.Groups.Add(item);
                }
            }
            else if (dinfo != null)
            {
                foreach (var item in dinfo?.Groups)
                {
                    finalInfo.Groups.Add(item);
                }
            }
            //调用controller方法验证model
            //var vmethod = Controller?.GetType().GetMethod("RedoValidation");
            foreach (var entity in EntityList)
            {
                //try
                //{
                //    vmethod.Invoke(Controller, new object[] { entity });
                //}
                //catch { }

                if (vm != null)
                {
                    vm.SetEntity(entity);
                    vm.ByPassBaseValidation = true;
                    vm.Validate();
                    var basevm = vm as BaseVM;
                    if (basevm?.MSD?.Count > 0)
                    {
                        foreach (var key in basevm.MSD.Keys)
                        {
                            foreach (var error in basevm.MSD[key])
                            {
                                ErrorListVM.EntityList.Add(new ErrorMessage { Message = error.ErrorMessage, Index = entity.ExcelIndex });
                            }
                        }
                    }
                }
                (vm as BaseVM)?.MSD.Clear();

                //在本地EntityList中验证是否有重复
                ValidateDuplicateData(finalInfo, entity);
            }
        }

        protected void SetEntityFieldValue(object entity, ExcelPropety ep, int rowIndex, string fieldName, T templateVM)
        {
            if (ep.FormatData != null)
            {
                ProcessResult processResult = ep.FormatData(ep.Value, templateVM);
                if (processResult != null)
                {
                    //未添加任何处理结果
                    if (processResult.EntityValues.Count == 0)
                    {
                        PropertyHelper.SetPropertyValue(entity, fieldName, ep.Value, stringBasedValue: true);
                    }
                    //字段为一对一
                    if (processResult.EntityValues.Count == 1)
                    {
                        ep.Value = processResult.EntityValues[0].FieldValue;
                        if (!string.IsNullOrEmpty(processResult.EntityValues[0].ErrorMsg))
                        {
                            ErrorListVM.EntityList.Add(new ErrorMessage { Message = processResult.EntityValues[0].ErrorMsg, ExcelIndex = rowIndex, Index = rowIndex });
                        }
                        PropertyHelper.SetPropertyValue(entity, fieldName, ep.Value, stringBasedValue: true);
                    }
                    //字段为一对多
                    if (processResult.EntityValues.Count > 1)
                    {
                        foreach (var entityValue in processResult.EntityValues)
                        {
                            if (!string.IsNullOrEmpty(entityValue.ErrorMsg))
                            {
                                ErrorListVM.EntityList.Add(new ErrorMessage { Message = entityValue.ErrorMsg, ExcelIndex = rowIndex, Index = rowIndex });
                            }
                            PropertyHelper.SetPropertyValue(entity, entityValue.FieldName, entityValue.FieldValue, stringBasedValue: true);
                        }
                    }
                }
            }
            else if (ep.FormatSingleData != null)
            {
                ep.FormatSingleData(ep.Value, templateVM, out string singleEntityValue, out string errorMsg);
                if (!string.IsNullOrEmpty(errorMsg))
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Message = errorMsg, ExcelIndex = rowIndex, Index = rowIndex });
                }
                PropertyHelper.SetPropertyValue(entity, fieldName, singleEntityValue, stringBasedValue: true);
            }
            else
            {
                PropertyHelper.SetPropertyValue(entity, fieldName, ep.Value, stringBasedValue: true);
            }
        }

        protected bool IsUpdateRecordDuplicated(DuplicatedInfo<P> checkCondition, P entity)
        {
            if (checkCondition != null && checkCondition.Groups.Count > 0)
            {
                //生成基础Query
                var baseExp = EntityList.AsQueryable();
                var modelType = typeof(P);
                ParameterExpression para = Expression.Parameter(modelType, "tm");
                //循环所有重复字段组
                foreach (var group in checkCondition.Groups)
                {
                    List<Expression> conditions = new List<Expression>();
                    //生成一个表达式，类似于 x=>x.Id != id，这是为了当修改数据时验证重复性的时候，排除当前正在修改的数据
                    var idproperty = modelType.GetSingleProperty("ID");
                    MemberExpression idLeft = Expression.Property(para, idproperty);
                    ConstantExpression idRight = Expression.Constant(entity.GetID());
                    BinaryExpression idNotEqual = Expression.NotEqual(idLeft, idRight);
                    conditions.Add(idNotEqual);
                    List<PropertyInfo> props = new List<PropertyInfo>();
                    //在每个组中循环所有字段
                    foreach (var field in group.Fields)
                    {
                        Expression exp = field.GetExpression(entity, para);
                        if (exp != null)
                        {
                            conditions.Add(exp);
                        }
                        //将字段名保存，为后面生成错误信息作准备
                        props.AddRange(field.GetProperties());
                    }
                    int count = 0;
                    if (conditions.Count > 1)
                    {
                        //循环添加条件并生成Where语句
                        Expression conExp = conditions[0];
                        for (int i = 1; i < conditions.Count; i++)
                        {
                            conExp = Expression.AndAlso(conExp, conditions[i]);
                        }

                        MethodCallExpression whereCallExpression = Expression.Call(
                             typeof(Queryable),
                             "Where",
                             new Type[] { modelType },
                             baseExp.Expression,
                             Expression.Lambda<Func<P, bool>>(conExp, new ParameterExpression[] { para }));
                        var result = baseExp.Provider.CreateQuery(whereCallExpression);

                        foreach (var res in result)
                        {
                            count++;
                        }
                    }
                    if (count > 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        protected void ValidateDuplicateData(DuplicatedInfo<P> checkCondition, P entity)
        {
            if (checkCondition != null && checkCondition.Groups.Count > 0)
            {
                //生成基础Query
                var baseExp = EntityList.AsQueryable();
                var modelType = typeof(P);
                ParameterExpression para = Expression.Parameter(modelType, "tm");
                //循环所有重复字段组
                foreach (var group in checkCondition.Groups)
                {
                    List<Expression> conditions = new List<Expression>();
                    //生成一个表达式，类似于 x=>x.Id != id，这是为了当修改数据时验证重复性的时候，排除当前正在修改的数据
                    var idproperty = modelType.GetSingleProperty("ExcelIndex");
                    MemberExpression idLeft = Expression.Property(para, idproperty);
                    ConstantExpression idRight = Expression.Constant(entity.ExcelIndex);
                    BinaryExpression idNotEqual = Expression.NotEqual(idLeft, idRight);
                    conditions.Add(idNotEqual);
                    List<PropertyInfo> props = new List<PropertyInfo>();
                    //在每个组中循环所有字段
                    foreach (var field in group.Fields)
                    {
                        Expression exp = field.GetExpression(entity, para);
                        if (exp != null)
                        {
                            conditions.Add(exp);
                        }
                        //将字段名保存，为后面生成错误信息作准备
                        props.AddRange(field.GetProperties());
                    }
                    int count = 0;
                    if (conditions.Count > 1)
                    {
                        //循环添加条件并生成Where语句
                        Expression whereCallExpression = baseExp.Expression;
                        for (int i = 0; i < conditions.Count; i++)
                        {
                            whereCallExpression = Expression.Call(
                                 typeof(Queryable),
                                 "Where",
                                 new Type[] { modelType },
                                 whereCallExpression,
                                 Expression.Lambda<Func<P, bool>>(conditions[i], new ParameterExpression[] { para }));
                        }
                        var result = baseExp.Provider.CreateQuery(whereCallExpression);

                        foreach (var res in result)
                        {
                            count++;
                        }
                    }
                    if (count > 0)
                    {
                        //循环拼接所有字段名
                        string AllName = "";
                        foreach (var prop in props)
                        {
                            string name = PropertyHelper.GetPropertyDisplayName(prop);
                            AllName += name + ",";
                        }
                        if (AllName.EndsWith(","))
                        {
                            AllName = AllName.Remove(AllName.Length - 1);
                        }
                        //如果只有一个字段重复，则拼接形成 xxx字段重复 这种提示
                        if (props.Count == 1)
                        {
                            ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.DuplicateError", AllName], Index = entity.ExcelIndex });
                        }
                        //如果多个字段重复，则拼接形成 xx，yy，zz组合字段重复 这种提示
                        else if (props.Count > 1)
                        {
                            ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.DuplicateGroupError", AllName], Index = entity.ExcelIndex });
                        }
                    }
                }
            }
        }


        private void TryValidateObject(object model, ValidationContext context, ICollection<ValidationResult> results)
        {
            var modelType = model.GetType();
            foreach (var p in modelType.GetProperties())
            {
                var propertyValue = p.GetValue(model);
                TryValidateProperty(propertyValue, context, results, p);
            }
        }

        private void TryValidateProperty(object value, ValidationContext context, ICollection<ValidationResult> results, PropertyInfo propertyInfo = null)
        {
            var modelType = context.ObjectType;
            if (propertyInfo == null)
            {
                propertyInfo = modelType.GetProperty(context.MemberName!);
            }

            if (propertyInfo != null)
            {
                var rules = propertyInfo.GetCustomAttributes(true).Where(i => i.GetType().BaseType == typeof(ValidationAttribute)).Cast<ValidationAttribute>();
                var displayName = propertyInfo.GetPropertyDisplayName();
                var memberName = propertyInfo.Name;
                foreach (var rule in rules)
                {
                    if (!rule.IsValid(value))
                    {
                        string errorMessage = "Error";
                        if (!string.IsNullOrEmpty(rule.ErrorMessage))
                        {
                            if (rule is RangeAttribute range)
                            {
                                if (range.Minimum != null && range.Maximum != null)
                                {
                                    errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName, range.Minimum, range.Maximum];
                                }
                                else if (range.Minimum != null)
                                {
                                    errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName, range.Minimum];
                                }
                                else if (range.Maximum != null)
                                {
                                    errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName, range.Maximum];
                                }
                            }
                            else if (rule is StringLengthAttribute sl)
                            {
                                if (sl.MaximumLength > 0 && sl.MinimumLength > 0)
                                {
                                    errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName, sl.MinimumLength, sl.MaximumLength];
                                }
                                else if (sl.MinimumLength > 0)
                                {
                                    errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName, sl.MinimumLength];
                                }
                                else if (sl.MaximumLength > 0)
                                {
                                    errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName, sl.MaximumLength];
                                }
                            }
                            else
                            {
                                errorMessage = Wtm.Localizer[rule.ErrorMessage, displayName];
                            }
                        }
                        results.Add(new ValidationResult(errorMessage, new string[] { memberName }));
                    }
                }
            }
        }


        /// <summary>
        /// 保存指定表中的数据
        /// </summary>
        /// <returns></returns>
        public virtual bool BatchSaveData()
        {
            if (!PrepareBatchSave())
            {
                return false;
            }
            //循环数据列表
            foreach (var item in EntityList)
            {
                //根据唯一性的设定查找数据库中是否有同样的数据
                P exist = IsDuplicateData(item, finalInfo);
                if (ReportIfMatchedByEarlierRow(item, exist))
                {
                    continue;
                }
                PrepareItemForSave(item, exist);
            }

            if (ErrorListVM.EntityList.Count > 0)
            {
                DoReInit();
                return false;
            }

            //如果没有错误，更新数据库
            if (EntityList.Count > 0)
            {
                try
                {
                    DC.SaveChanges();
                }
                catch (Exception e)
                {
                    SetExceptionMessage(e, null);
                    DoReInit();
                    return false;
                }
            }
            DeleteRequestedFilesAfterSave();
            DeleteUploadFile();

            return true;
        }

        /// <summary>
        /// 保存指定表中的数据的异步版本（可选），验证、重复数据判断、覆盖、保存与删除上传文件的逻辑与 <see cref="BatchSaveData"/> 一致，
        /// 只是以异步方式访问数据库（重复数据判断使用 <see cref="IsDuplicateDataAsync"/>，保存使用 <c>SaveChangesAsync</c>）。
        /// 如果子类覆盖了同步的 <see cref="BatchSaveData"/> 而没有覆盖本方法，会直接调用 <see cref="BatchSaveData"/> 并返回其结果，让既有的覆盖逻辑不被略过。
        /// 本方法中以下步骤仍然是同步的：<see cref="SetEntityList"/>（解析 Excel）、<see cref="SetValidateCheck"/>（包含其中的重复数据验证）、删除文件（<c>WtmFileProvider</c> 没有异步 API）。
        /// 如果查询所用的 provider 不支持异步，重复数据判断改用同步查询，不会抛例外。
        /// 与同步版本不同的是取消：<paramref name="cancellationToken"/> 已取消时（调用前或保存期间）会抛出 <see cref="OperationCanceledException"/>，
        /// 不会像其他保存例外一样被转成导入错误信息，也不会删除上传的文件；本方法不会写入已被追踪但尚未保存的变更，但它们仍留在 DC 的追踪中，取消后应丢弃该 DC（或不要再对同一个 DC 调用 SaveChanges）。
        /// 异步路径使用 <c>SaveChangesAsync</c>，如果自定义的 DataContext 只覆盖了同步的 <c>SaveChanges</c>（例如审计逻辑），需同时覆盖 <c>SaveChangesAsync</c>。
        /// 框架内部仍然调用同步的 <see cref="BatchSaveData"/>，只有消费端明确调用本方法时才会走异步路径
        /// </summary>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>true 代表保存成功，false 代表有错误，错误信息在 <see cref="ErrorListVM"/> 中</returns>
        public virtual async Task<bool> BatchSaveDataAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OverridesBatchSaveData(GetType()))
            {
                return BatchSaveData();
            }
            if (!PrepareBatchSave())
            {
                return false;
            }
            //循环数据列表
            foreach (var item in EntityList)
            {
                //根据唯一性的设定查找数据库中是否有同样的数据
                P exist = await IsDuplicateDataAsync(item, finalInfo, cancellationToken);
                if (ReportIfMatchedByEarlierRow(item, exist))
                {
                    continue;
                }
                PrepareItemForSave(item, exist);
            }

            if (ErrorListVM.EntityList.Count > 0)
            {
                DoReInit();
                return false;
            }

            //如果没有错误，更新数据库
            if (EntityList.Count > 0)
            {
                try
                {
                    await DC.SaveChangesAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    //取消不是导入错误，交给调用方处理
                    throw;
                }
                catch (Exception e)
                {
                    SetExceptionMessage(e, null);
                    DoReInit();
                    return false;
                }
            }
            DeleteRequestedFilesAfterSave();
            DeleteUploadFile();

            return true;
        }

        /// <summary>
        /// Deletes the files that the form asked to remove (<see cref="BaseVM.DeletedFileIds"/>) once the import has been saved; an import that
        /// failed or was refused leaves them alone. An import has no stored record that refers to files: only a policy (or the compatibility
        /// setting) lets an id through.
        /// </summary>
        private void DeleteRequestedFilesAfterSave()
        {
            if (DeletedFileIds != null && DeletedFileIds.Count > 0 && Wtm.ServiceProvider != null)
            {
                var fp = Wtm.ServiceProvider.GetRequiredService<WtmFileProvider>();
                fp.DeleteRequestedFiles(DeletedFileIds, null, Wtm.CreateDC(false), "Import");
            }
        }

        private static readonly ConcurrentDictionary<Type, bool> _overridesBatchSaveData = new ConcurrentDictionary<Type, bool>();

        /// <summary>
        /// 判断实际类型是否覆盖了同步的 BatchSaveData（BatchSaveData 的声明类型不是 BaseImportVM 本身），结果按类型缓存
        /// </summary>
        private static bool OverridesBatchSaveData(Type type)
        {
            return _overridesBatchSaveData.GetOrAdd(type, static t =>
            {
                var declaring = t.GetMethod(nameof(BatchSaveData), BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)?.DeclaringType;
                return declaring == null || !(declaring.IsGenericType && declaring.GetGenericTypeDefinition() == typeof(BaseImportVM<,>));
            });
        }

        /// <summary>
        /// 保存前的准备：解析数据、验证数据；有错误时返回 false。同步与异步的 BatchSaveData 共用
        /// </summary>
        private bool PrepareBatchSave()
        {
            //每次保存都重新记录已被对应到的既有数据，不沿用上一次保存的状态
            _matchedExistRows.Clear();
            _matchedExistRowsByInstance.Clear();

            //进行赋值
            SetEntityList();
            foreach (var entity in EntityList)
            {
                var context = new ValidationContext(entity);
                var validationResults = new List<ValidationResult>();
                TryValidateObject(entity, context, validationResults);
                if (validationResults.Count > 0)
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Message = validationResults.FirstOrDefault()?.ErrorMessage ?? "Error", ExcelIndex = entity.ExcelIndex, Index = entity.ExcelIndex });
                }
            }
            if (ErrorListVM.EntityList.Count > 0)
            {
                DoReInit();
                return false;
            }

            //执行验证
            SetValidateCheck();
            if (ErrorListVM.EntityList.Count > 0)
            {
                DoReInit();
                return false;
            }
            return true;
        }

        //本次导入中已经写过 log 的属性（model+属性名），同一个属性不会因为每一行都失败而重复写 log
        private readonly HashSet<string> _loggedUpdatePropertyFailures = new HashSet<string>();

        /// <summary>
        /// DC.UpdateProperty 对覆盖的属性抛出例外时写入一次警告 log（内容只有 model、属性名与例外类型／信息，不含单元格的值）。
        /// 使用 <see cref="WTMContext.LoggerFactory"/> 的 ILogger，不使用 <c>Wtm.DoLog</c>（会走 ActionLog 的数据库记录）；
        /// 没有 Wtm 或 LoggerFactory 时什么都不做，写 log 本身的任何失败也不会影响导入
        /// </summary>
        private void LogUpdatePropertyFailure(string propertyName, Exception ex)
        {
            try
            {
                var key = typeof(P).FullName + "." + propertyName;
                if (!_loggedUpdatePropertyFailures.Add(key))
                {
                    return;
                }
                var logger = Wtm?.LoggerFactory?.CreateLogger("WalkingTec.Mvvm.Core.BaseImportVM");
                logger?.LogWarning("Import overwrite could not mark property {Property} of {Model} as modified ({ExceptionType}); the import result is not affected",
                    propertyName, typeof(P).Name, ex.GetType().Name);
            }
            catch
            {
            }
        }

        //本次保存中已经被某一行对应到的既有数据（键为主键，主键缺失或不可用时为实例本身），值为那一行的行号
        private readonly Dictionary<object, long> _matchedExistRows = new Dictionary<object, long>();
        //主键不可用时按实例比对（强制使用引用相等，即使 Model 覆盖了 Equals／GetHashCode）
        private readonly Dictionary<P, long> _matchedExistRowsByInstance = new Dictionary<P, long>(ReferenceEqualityComparer.Instance as IEqualityComparer<P>);

        /// <summary>
        /// 覆盖模式下，同一条既有数据被文件中前面的行对应过时（例如两行分别通过不同的重复字段组对应到同一条数据），
        /// 为当前行加入错误并返回 true，调用方应略过该行（不把它的值覆盖到 <paramref name="exist"/>）；其余行继续处理，让所有冲突一起报告。
        /// 以主键比对（不要求同一个实例，所以 NoTracking 时也有效）；主键缺失或不可用（null、空字符串、类型默认值）时只在实例相同时才算同一条，避免误报。
        /// 不记录也不输出任何储存格的值。同步与异步的 BatchSaveData 共用
        /// </summary>
        private bool ReportIfMatchedByEarlierRow(P item, P exist)
        {
            if (IsOverWriteExistData == false || exist == null)
            {
                return false;
            }
            object key = GetUsableKey(exist);
            long earlierRow;
            if (key != null ? _matchedExistRows.TryGetValue(key, out earlierRow) : _matchedExistRowsByInstance.TryGetValue(exist, out earlierRow))
            {
                //下游自己的资源文件可能还没有这个键：没有本地化文字时使用内置的英文，仍然包含前面那一行的行号
                var localized = CoreProgram._localizer?["Sys.ImportRecordMatchedByMultipleRows", earlierRow];
                var message = localized == null || localized.ResourceNotFound
                    ? $"This row matches the same existing record as row {earlierRow}. Change the file so that each existing record matches only one row"
                    : localized.Value;
                ErrorListVM.EntityList.Add(new ErrorMessage { Message = message, Index = item.ExcelIndex });
                return true;
            }
            if (key != null)
            {
                _matchedExistRows[key] = item.ExcelIndex;
            }
            else
            {
                _matchedExistRowsByInstance[exist] = item.ExcelIndex;
            }
            return false;
        }

        private static object GetUsableKey(P entity)
        {
            try
            {
                var id = entity.GetID();
                if (id == null)
                {
                    return null;
                }
                if (id is string str)
                {
                    return str.Length == 0 ? null : str;
                }
                if (id.GetType().IsValueType && id.Equals(Activator.CreateInstance(id.GetType())))
                {
                    return null;
                }
                return id;
            }
            catch
            {
                //没有 ID 属性等无法取得主键的情况：退回以实例比对
                return null;
            }
        }

        /// <summary>
        /// 根据数据库中是否已有重复数据（<paramref name="exist"/>），覆盖已有数据或把新数据加入 DC；同步与异步的 BatchSaveData 共用
        /// </summary>
        private void PrepareItemForSave(P item, P exist)
        {
            var ModelType = typeof(P);
            //如果设置了覆盖功能
            if (IsOverWriteExistData)
            {
                if (exist != null)
                {
                    //如果有重复数据，则进行修改
                    var tempPros = typeof(T).GetFields();
                    var protectMembers = ProtectGenericEditMembers;
                    foreach (var pro in tempPros)
                    {
                        var excelProp = Template.GetType().GetField(pro.Name).GetValue(Template) as ExcelPropety;
                        var proToSet = typeof(P).GetSingleProperty(excelProp.FieldName);
                        //the tenant code and the validity flag of an existing record are not overwritten by an import (FORK.md section 40)
                        if (proToSet != null && protectMembers && ModelPropertyUpdateRules.IsProtectedImportMember(typeof(P), proToSet.Name))
                        {
                            continue;
                        }
                        if (proToSet != null)
                        {
                            var val = proToSet.GetValue(item);
                            PropertyHelper.SetPropertyValue(exist, excelProp.FieldName, val, stringBasedValue: true);
                            //[NotMapped]、导航属性（TopBasePoco 或元素为 TopBasePoco 的 List）不是数据库栏位，DC.UpdateProperty 对它们一定会抛例外，直接略过（值仍然已经赋给 exist）；
                            //其他 List（例如映射为原生集合的 List<string>）和数组不在此列，照旧调用 UpdateProperty
                            var proType = proToSet.PropertyType;
                            if (proToSet.GetCustomAttribute<NotMappedAttribute>() != null
                                || (proType.IsList() && typeof(TopBasePoco).IsAssignableFrom(proType.GenericTypeArguments[0]))
                                || proType.IsSubclassOf(typeof(TopBasePoco)))
                            {
                                continue;
                            }
                            try
                            {
                                DC.UpdateProperty(exist, proToSet.Name);
                            }
                            catch (Exception ex)
                            {
                                //其他无法标记为已修改的属性（例如以 fluent 设定排除的属性）：导入结果不变，只写入一次 log
                                LogUpdatePropertyFailure(proToSet.Name, ex);
                            }
                        }
                    }

                    if (tempPros.Where(x => x.Name == "UpdateTime").SingleOrDefault() == null)
                    {
                        if (typeof(IBasePoco).IsAssignableFrom(exist.GetType()))
                        {
                            (exist as IBasePoco).UpdateTime = DateTime.Now;
                            DC.UpdateProperty(exist, "UpdateTime");
                        }
                    }

                    if (tempPros.Where(x => x.Name == "UpdateBy").SingleOrDefault() == null)
                    {
                        if (typeof(IBasePoco).IsAssignableFrom(exist.GetType()))
                        {
                            (exist as IBasePoco).UpdateBy = LoginUserInfo.ITCode;
                            DC.UpdateProperty(exist, "UpdateBy");
                        }
                    }
                    exist.ExcelIndex = item.ExcelIndex;
                    //DC.UpdateEntity(exist);

                    return;
                }
                else
                {
                    if (typeof(IPersistPoco).IsAssignableFrom(item.GetType()))
                    {
                        (item as IPersistPoco).IsValid = true;
                    }
                }
            }
            else
            {
                if (exist == null)
                {
                    if (typeof(IPersistPoco).IsAssignableFrom(ModelType))
                    {
                        (item as IPersistPoco).IsValid = true;
                    }
                }
            }
            //进行添加操作
            if (typeof(IBasePoco).IsAssignableFrom(item.GetType()))
            {
                (item as IBasePoco).CreateTime = DateTime.Now;
                (item as IBasePoco).CreateBy = LoginUserInfo?.ITCode;
            }
            if (typeof(ITenant).IsAssignableFrom(ModelType))
            {
                ITenant ent = item as ITenant;
                ent.TenantCode = LoginUserInfo?.CurrentTenant;
            }

            DC.Set<P>().Add(item);
        }

        /// <summary>
        /// 导入成功后删除上传的文件；同步与异步的 BatchSaveData 共用
        /// </summary>
        private void DeleteUploadFile()
        {
            if (string.IsNullOrEmpty(UploadFileId) == false && Wtm.ServiceProvider != null && IsUploadFileAuthorized())
            {
                var fp = Wtm.ServiceProvider.GetRequiredService<WtmFileProvider>();
                // the connection the file was read from
                fp.DeleteFile(UploadFileId, Wtm.CreateDC(false));
            }
        }

        /// <summary>
        /// 批量插入数据库操作，支持SqlServer
        /// </summary>
        /// <typeparam name="K"></typeparam>
        /// <param name="dc">data context</param>
        /// <param name="tableName"></param>
        /// <param name="list"></param>
        protected static void BulkInsert<K>(IDataContext dc, string tableName, IList<K> list)
        {
            //using (var bulkCopy = new SqlBulkCopy(dc.CSName))
            //{
            //    bulkCopy.BatchSize = list.Count;
            //    bulkCopy.DestinationTableName = tableName;

            //    var table = new DataTable();
            //    var props = typeof(K).GetAllProperties().Distinct(x => x.Name);

            ///
            //    foreach (var propertyInfo in props)
            //    {
            //        var notmapped = propertyInfo.GetCustomAttribute<NotMappedAttribute>();
            //        var notobject = propertyInfo.PropertyType.Namespace.Equals("System") || propertyInfo.PropertyType.IsEnumOrNullableEnum();
            //        if (notmapped == null && notobject)
            //        {
            //            string Name = dc.GetFieldName<K>(propertyInfo.Name);
            //            bulkCopy.ColumnMappings.Add(Name, Name);
            //            table.Columns.Add(Name, Nullable.GetUnderlyingType(propertyInfo.PropertyType) ?? propertyInfo.PropertyType);
            //        }
            //    }

            ///
            //    var values = new object[table.Columns.Count];
            //    foreach (var item in list)
            //    {
            //        var Index = 0;
            //        foreach (var propertyInfo in props)
            //        {
            //            var notmapped = propertyInfo.GetCustomAttribute<NotMappedAttribute>();
            //            var notobject = propertyInfo.PropertyType.Namespace.Equals("System") || propertyInfo.PropertyType.IsEnumOrNullableEnum();
            //            if (notmapped == null && notobject)
            //            {
            //                values[Index] = propertyInfo.GetValue(item);
            //                Index++;
            //            }
            //        }
            //        table.Rows.Add(values);
            //    }
            #region
            //    string Discriminator = dc.GetFieldName<K>("Discriminator");
            //    if (!string.IsNullOrEmpty(Discriminator))
            //    {
            //        bulkCopy.ColumnMappings.Add("Discriminator", "Discriminator");
            //        table.Columns.Add("Discriminator", typeof(string));
            //        for (int i = 0; i < table.Rows.Count; i++)
            //        {
            //            table.Rows[i]["Discriminator"] = typeof(K).Name;
            //        }
            //    }
            //    bulkCopy.WriteToServer(table);
            //}
        }
        #endregion

        ///
        /// <summary>
#region
        /// </summary>
        /// <param name="row">
        /// <param name="colCount">
        /// <returns>
        #endregion

        #region 复制Excel属性
        /// <summary>
        /// 复制Excel属性
        /// </summary>
        /// <param name="excelPropety">单元格属性</param>
        /// <returns>复制后的单元格</returns>
        private ExcelPropety CopyExcelPropety(ExcelPropety excelPropety)
        {
            ExcelPropety ep = new ExcelPropety
            {
                BackgroudColor = excelPropety.BackgroudColor,
                ColumnName = excelPropety.ColumnName,
                DataType = excelPropety.DataType,
                ResourceType = excelPropety.ResourceType,
                IsNullAble = excelPropety.IsNullAble,
                ListItems = excelPropety.ListItems,
                MaxValuseOrLength = excelPropety.MaxValuseOrLength,
                MinValueOrLength = excelPropety.MinValueOrLength,
                Value = excelPropety.Value,
                SubTableType = excelPropety.SubTableType,
                CharCount = excelPropety.CharCount,
                ReadOnly = excelPropety.ReadOnly,
                FormatData = excelPropety.FormatData,
                FormatSingleData = excelPropety.FormatSingleData,
                FieldName = excelPropety.FieldName
            };
            List<ExcelPropety> li = new List<ExcelPropety>();
            foreach (var item in excelPropety.DynamicColumns)
            {
                li.Add(CopyExcelPropety(item));
            }
            ep.DynamicColumns = li;
            return ep;
        }
        #endregion

        #region 设置异常信息
        /// <summary>
        /// 设置错误信息
        /// </summary>
        /// <param name="e">异常</param>
        /// <param name="id">数据Id</param>
        protected void SetExceptionMessage(Exception e, long? id)
        {
            //检查是否为数据库操作错误
            if (e is DbUpdateException)
            {
                var de = e as DbUpdateException;
                if (de.Entries != null)
                {
                    if (de.Entries.Count == 0)
                    {
                        ErrorListVM.EntityList.Add(new ErrorMessage { Index = 0, Message = e.Message + e.InnerException?.Message });
                    }
                    //循环此错误相关的数据
                    foreach (var ent in de.Entries)
                    {
                        //获取错误数据Id
                        var errorId = (long)((ent.Entity as TopBasePoco).ExcelIndex);
                        //根据State判断修改或删除操作，输出不同的错误信息
                        if (ent.State == EntityState.Deleted)
                        {
                            ErrorListVM.EntityList.Add(new ErrorMessage { Index = errorId, Message = CoreProgram._localizer?["Sys.DataCannotDelete"] });
                        }
                        else if (ent.State == EntityState.Modified)
                        {
                            ErrorListVM.EntityList.Add(new ErrorMessage { Index = errorId, Message = CoreProgram._localizer?["Sys.EditFailed"] });
                        }
                        else
                        {
                            ErrorListVM.EntityList.Add(new ErrorMessage { Index = errorId, Message = de.Message });
                        }
                    }
                }
            }
            //对于其他类型的错误，直接添加错误信息
            else
            {
                if (id != null)
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Index = id.Value, Message = e.Message });
                }
                else
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Index = 0, Message = e.Message });
                }
            }
        }
        #endregion

        #region 验证数据重复

        /// <summary>
        /// 判断数据是否在库中存在重复数据
        /// </summary>
        /// <param name="Entity">要验证的数据</param>
        /// <param name="checkCondition">验证表达式</param>
        /// <returns>null代表没有重复</returns>
        protected P IsDuplicateData(P Entity, DuplicatedInfo<P> checkCondition)
        {
            foreach (var (result, props) in BuildDuplicateQueries(Entity, checkCondition))
            {
                foreach (var res in result)
                {
                    ReportDuplicateData(Entity, props);
                    return res as P;
                }
            }
            return null;
        }

        /// <summary>
        /// 判断数据是否在库中存在重复数据的异步版本，查询条件（包含租户条件）与 <see cref="IsDuplicateData"/> 一致，只是以异步方式取得数据。
        /// 如果查询所用的 provider 不支持异步，改用同步枚举，不会抛例外。<see cref="SetValidateCheck"/> 与 <see cref="ValidateDuplicateData"/> 仍然使用同步版本
        /// </summary>
        /// <param name="Entity">要验证的数据</param>
        /// <param name="checkCondition">验证表达式</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>null代表没有重复</returns>
        protected async Task<P> IsDuplicateDataAsync(P Entity, DuplicatedInfo<P> checkCondition, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (result, props) in BuildDuplicateQueries(Entity, checkCondition))
            {
                //只有查询的 provider 支持异步（EF Core）时才以异步方式执行，否则退回同步枚举，避免 AsAsyncEnumerable 抛出 InvalidOperationException
                if (result.Provider is IAsyncQueryProvider)
                {
                    await foreach (var res in result.AsAsyncEnumerable().WithCancellation(cancellationToken))
                    {
                        ReportDuplicateData(Entity, props);
                        return res;
                    }
                }
                else
                {
                    foreach (var res in result)
                    {
                        ReportDuplicateData(Entity, props);
                        return res;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// 根据重复字段组逐组生成查询（有条件的组才会产生查询，惰性生成，前一组查到数据后不会再处理后面的组），同时返回该组的字段，用于生成错误信息；
        /// 同步与异步的重复数据判断共用，所以两者的查询条件一致
        /// </summary>
        private IEnumerable<(IQueryable<P> Query, List<PropertyInfo> Props)> BuildDuplicateQueries(P Entity, DuplicatedInfo<P> checkCondition)
        {
            //获取设定的重复字段信息
            if (checkCondition != null && checkCondition.Groups.Count > 0)
            {
                //生成基础Query
                var baseExp = DC.Set<P>().AsQueryable();
                var modelType = typeof(P);
                ParameterExpression para = Expression.Parameter(modelType, "tm");
                //循环所有重复字段组
                foreach (var group in checkCondition.Groups)
                {
                    List<Expression> conditions = new List<Expression>();
                    //生成一个表达式，类似于 x=>x.Id != id，这是为了当修改数据时验证重复性的时候，排除当前正在修改的数据
                    //在每个组中循环所有字段
                    List<PropertyInfo> props = new List<PropertyInfo>();
                    //在每个组中循环所有字段
                    foreach (var field in group.Fields)
                    {
                        Expression exp = field.GetExpression(Entity, para);
                        if (exp != null)
                        {
                            conditions.Add(exp);
                        }
                        //将字段名保存，为后面生成错误信息作准备
                        props.AddRange(field.GetProperties());
                    }
                    if (typeof(ITenant).IsAssignableFrom(modelType) && props.Any(x => x.Name.ToLower() == "tenantcode") == false && Wtm?.ConfigInfo.EnableTenant == true && group.UseTenant == true)
                    {
                        ITenant ent = Entity as ITenant;
                        ent.TenantCode = LoginUserInfo.CurrentTenant;
                        var f = new DuplicatedField<P>(x => (x as ITenant).TenantCode);
                        Expression exp = f.GetExpression(Entity, para);
                        conditions.Add(exp);
                    }
                    if (conditions.Count > 0)
                    {
                        //循环添加条件并生成Where语句
                        Expression whereCallExpression = baseExp.Expression;
                        for (int i = 0; i < conditions.Count; i++)
                        {
                            whereCallExpression = Expression.Call(
                                 typeof(Queryable),
                                 "Where",
                                 new Type[] { modelType },
                                 whereCallExpression,
                                 Expression.Lambda<Func<P, bool>>(conditions[i], new ParameterExpression[] { para }));
                        }
                        yield return (baseExp.Provider.CreateQuery<P>(whereCallExpression), props);
                    }
                }
            }
        }

        /// <summary>
        /// 查到重复数据且没有设置覆盖功能时，生成重复数据的错误信息
        /// </summary>
        private void ReportDuplicateData(P Entity, List<PropertyInfo> props)
        {
            if (IsOverWriteExistData == false)
            {
                //循环拼接所有字段名
                string AllName = "";
                foreach (var prop in props)
                {
                    string name = PropertyHelper.GetPropertyDisplayName(prop);
                    AllName += name + ",";
                }
                if (AllName.EndsWith(","))
                {
                    AllName = AllName.Remove(AllName.Length - 1);
                }
                //如果只有一个字段重复，则拼接形成 xxx字段重复 这种提示
                if (props.Count == 1)
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.DuplicateError", AllName], Index = Entity.ExcelIndex });
                }
                //如果多个字段重复，则拼接形成 xx，yy，zz组合字段重复 这种提示
                else if (props.Count > 1)
                {
                    ErrorListVM.EntityList.Add(new ErrorMessage { Message = CoreProgram._localizer?["Sys.DuplicateGroupError", AllName], Index = Entity.ExcelIndex });
                }

            }
        }
        #endregion

        protected DuplicatedInfo<P> CreateFieldsInfo(params DuplicatedField<P>[] FieldExps)
        {
            DuplicatedInfo<P> d = new DuplicatedInfo<P>();
            d.AddGroup(FieldExps);
            return d;
        }

        /// <summary>
        /// 创建一个简单重复数据信息
        /// </summary>
        /// <param name="FieldExp">重复数据的字段</param>
        /// <returns>重复数据信息</returns>
        public static DuplicatedField<P> SimpleField(Expression<Func<P, object>> FieldExp)
        {
            return new DuplicatedField<P>(FieldExp);
        }

        /// <summary>
        /// 创建一个关联到其他表数组中数据的重复信息
        /// </summary>
        /// <typeparam name="V">关联表类</typeparam>
        /// <param name="MiddleExp">指向关联表类数组的Lambda</param>
        /// <param name="FieldExps">指向最终字段的Lambda</param>
        /// <returns>重复数据信息</returns>
        public static DuplicatedField<P> SubField<V>(Expression<Func<P, List<V>>> MiddleExp, params Expression<Func<V, object>>[] FieldExps)
        {
            return new ComplexDuplicatedField<P, V>(MiddleExp, FieldExps);
        }

        public ErrorObj GetErrorJson()
        {
            var mse = new ErrorObj();
            mse.Form = new Dictionary<string, string>();
            var err = ErrorListVM?.EntityList?.Where(x => x.Index == 0).FirstOrDefault()?.Message;
            if (string.IsNullOrEmpty(err))
            {
                Models.IWtmFile fa = null;
                if(Wtm.ServiceProvider == null) {
                    return mse;
                }
                if (IsUploadFileAuthorized() == false)
                {
                    mse.Form.Add("Entity.Import", CoreProgram._localizer?["Sys.WrongTemplate"]);
                    return mse;
                }
                var fp = Wtm.ServiceProvider.GetRequiredService<WtmFileProvider>();
                fa = fp.GetFile(UploadFileId, true, DC);
                var propetys = Template.GetType().GetFields().Where(x => x.FieldType == typeof(ExcelPropety)).ToList();
                List<ExcelPropety> excelPropetys = new List<ExcelPropety>();
                for (int porpetyIndex = 0; porpetyIndex < propetys.Count(); porpetyIndex++)
                {
                    ExcelPropety ep = (ExcelPropety)propetys[porpetyIndex].GetValue(Template);
                    excelPropetys.Add(ep);
                }
                int columnCount = excelPropetys.Count;
                var dynamicColumn = excelPropetys.Where(x => x.DataType == ColumnDataType.Dynamic).FirstOrDefault();
                if (dynamicColumn != null)
                {
                    columnCount = columnCount + dynamicColumn.DynamicColumns.Count - 1;
                }
                byte[] newBytes;
                // new MemoryStream(byte[]) is fixed-size and cannot be opened for writing: the package has to grow when it is saved
                using (var ms = new MemoryStream())
                {
                    ms.Write(excelData, 0, excelData.Length);
                    ms.Position = 0;
                    using (var doc = SpreadsheetDocument.Open(ms, true))
                    {
                        var workbookPart = doc.WorkbookPart;
                        var sheets = workbookPart.Workbook.GetFirstChild<Sheets>().Elements<Sheet>().ToList();
                        if (sheets.Count > 0)
                        {
                            var dataPart = (WorksheetPart)workbookPart.GetPartById(sheets[0].Id);
                            var sheetData = dataPart.Worksheet.GetFirstChild<SheetData>();

                            foreach (var e in ErrorListVM?.EntityList)
                            {
                                if (e.Index > 0)
                                {
                                    // ErrorMessage.Index is the 1-based sheet row, the same as Row.RowIndex
                                    uint rowIdx = (uint)e.Index;
                                    Row row = sheetData.Elements<Row>().FirstOrDefault(r => r.RowIndex == rowIdx);
                                    if (row != null)
                                    {
                                        string colLetter = OpenXmlHelper.GetColumnLetter(columnCount);
                                        string cellRef = $"{colLetter}{rowIdx}";
                                        Cell errorCell = new Cell() { CellReference = cellRef };
                                        errorCell.DataType = CellValues.InlineString;
                                        errorCell.AppendChild(new InlineString(new Text(e.Message)));
                                        row.AppendChild(errorCell);
                                    }
                                }
                            }
                        }
                        workbookPart.Workbook.Save();
                    }
                    // read the bytes only after the document is disposed, which is when the changed parts are written into the stream
                    newBytes = ms.ToArray();
                }
                using (var uploadMs = new MemoryStream(newBytes))
                {
                    uploadMs.Position = 0;
                    var newfile = fp.Upload("Error-" + fa.FileName, uploadMs.Length, uploadMs);
                    err = CoreProgram._localizer?["Sys.ImportError"];
                    mse.Form.Add("Entity.Import", err);
                    mse.Form.Add("Entity.ErrorFileId", newfile.GetID());
                }
            }
            else
            {
                mse.Form.Add("Entity.Import", err);
            }
            return mse;
        }
    }

    public class ErrorMessage : TopBasePoco
    {
        [Display(Name = "Sys.RowIndex")]
        public long Index { get; set; }

        [Display(Name = "Sys.CellIndex")]
        public long Cell { get; set; }
        [Display(Name = "Sys.ErrorMsg")]
        public string Message { get; set; }
    }

    /// <summary>
    /// 错误数据列表
    /// </summary>
    public class TemplateErrorListVM : BasePagedListVM<ErrorMessage, BaseSearcher>
    {

        public TemplateErrorListVM()
        {
            EntityList = new List<ErrorMessage>();
            NeedPage = false;
        }

        protected override IEnumerable<IGridColumn<ErrorMessage>> InitGridHeader()
        {
            return new List<GridColumn<ErrorMessage>>{
                this.MakeGridHeader(x => x.Index, 60),
                this.MakeGridHeader(x => x.Message)
            };
        }

        public override IOrderedQueryable<ErrorMessage> GetSearchQuery()
        {
            return EntityList.AsQueryable().OrderBy(x => x.Index);
        }
    }

}
