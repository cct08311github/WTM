using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WalkingTec.Mvvm.Core.Json;
using WalkingTec.Mvvm.Core.Test.Excel;
using WalkingTec.Mvvm.Mvc;
using WalkingTec.Mvvm.Mvc.Filters;
using WalkingTec.Mvvm.Test.Mock;

namespace WalkingTec.Mvvm.Core.Test
{
    /// <summary>
    /// #564: the rows of a child list (form edit) and of a list edit were all updated with the fields that the first row of the request carried: a field
    /// that only a later row carried was dropped, and a field that only the first row carried was overwritten with an empty value in the others.
    /// Now each row is updated with its own fields; a row without any recorded field still uses those of the first one.
    /// </summary>
    [TestClass]
    public class PerRowEditFieldsTest
    {
        private string _seed;
        private Guid _schoolId;
        private Guid _first;
        private Guid _second;
        private JsonSerializerOptions _previousDefault;
        private JsonSerializerOptions _previousPost;

        [TestCleanup]
        public void Cleanup()
        {
            CoreProgram.DefaultJsonOption = _previousDefault;
            CoreProgram.DefaultPostJsonOption = _previousPost;
        }

        [TestInitialize]
        public void Init()
        {
            // the options an application uses for its request bodies (also published as CoreProgram.DefaultJsonOption)
            _previousDefault = CoreProgram.DefaultJsonOption;
            _previousPost = CoreProgram.DefaultPostJsonOption;
            new JsonOptions().UseWtmJsonOptions();
            _seed = Guid.NewGuid().ToString();
            var school = new School { ID = Guid.NewGuid(), SchoolCode = "100", SchoolName = "school", SchoolType = SchoolTypeEnum.PUB, Remark = "r" };
            var first = Stored("001", "one");
            var second = Stored("002", "two");
            first.SchoolId = second.SchoolId = school.ID;
            using var dc = Dc();
            dc.Set<School>().Add(school);
            dc.Set<Major>().AddRange(first, second);
            dc.SaveChanges();
            (_schoolId, _first, _second) = (school.ID, first.ID, second.ID);
        }

        private static Major Stored(string code, string name) => new Major { ID = Guid.NewGuid(), MajorCode = code, MajorName = name, MajorType = MajorTypeEnum.Required, Remark = "stored", CreateBy = "alice" };

        private DataContext Dc() => new DataContext(_seed, DBTypeEnum.Memory);

        private Major Read(Guid id)
        {
            using var dc = Dc();
            return dc.Set<Major>().AsNoTracking().Single(x => x.ID == id);
        }

        /// <summary>"code|name|remark" as stored.</summary>
        private string Text(Guid id)
        {
            var row = Read(id);
            return $"{row.MajorCode}|{row.MajorName}|{row.Remark}";
        }

        private BaseCRUDVM<School> ChildVm(IEnumerable<Major> rows, params string[] keys)
        {
            var vm = new BaseCRUDVM<School> { Wtm = MockWtmContext.CreateWtmContext(Dc(), "bob") };
            vm.Entity = new School { ID = _schoolId, Majors = rows.ToList() };
            vm.FC = keys.ToDictionary(x => "Entity.Majors" + x, x => (object)"");
            return vm;
        }

        private BasePagedListVM<Major, BaseSearcher> ListVm(IEnumerable<Major> rows, params string[] keys)
        {
            var vm = new BasePagedListVM<Major, BaseSearcher> { Wtm = MockWtmContext.CreateWtmContext(Dc(), "bob") };
            vm.EntityList = rows.ToList();
            vm.FC = keys.ToDictionary(x => "EntityList" + x, x => (object)"");
            return vm;
        }

        private static async Task Save(BaseCRUDVM<School> vm, bool useAsync, bool all = false)
        {
            if (useAsync) await vm.DoEditAsync(all); else vm.DoEdit(all);
            Assert.IsTrue(vm.MSD.IsValid);
        }

        // ---- child rows of a form -----------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Child_AFieldThatOnlyALaterRowCarries_IsUpdated(bool useAsync)
        {
            var vm = ChildVm(new[] { new Major { ID = _first, MajorCode = "011" }, new Major { ID = _second, MajorCode = "012", MajorName = "renamed" } },
                "[0].ID", "[0].MajorCode", "[1].ID", "[1].MajorCode", "[1].MajorName");

            await Save(vm, useAsync);

            Assert.AreEqual("011|one|stored", Text(_first));
            Assert.AreEqual("012|renamed|stored", Text(_second));
            Assert.AreEqual("bob", Read(_second).UpdateBy);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Child_AFieldThatOnlyTheFirstRowCarries_KeepsTheStoredValueInTheOthers(bool useAsync)
        {
            var vm = ChildVm(new[] { new Major { ID = _first, MajorCode = "011", MajorName = "renamed" }, new Major { ID = _second, MajorCode = "012" } },
                "[0].MajorCode", "[0].MajorName", "[1].MajorCode");

            await Save(vm, useAsync);

            Assert.AreEqual("011|renamed|stored", Text(_first));
            Assert.AreEqual("012|two|stored", Text(_second));
        }

        [TestMethod]
        public async Task Child_ARowWithoutAnyRecordedField_UsesTheFieldsOfTheFirstRow()
        {
            var vm = ChildVm(new[] { new Major { ID = _first, MajorCode = "011", MajorName = "x" }, new Major { ID = _second, MajorCode = "012", MajorName = "x" } }, "[0].MajorCode");

            await Save(vm, false);

            Assert.AreEqual("011|one|stored", Text(_first));
            Assert.AreEqual("012|two|stored", Text(_second));
        }

        [TestMethod]
        public async Task Child_ANewFirstRowWithFewerFields_DoesNotLimitTheStoredRows()
        {
            var added = Guid.NewGuid();
            var vm = ChildVm(new[]
                {
                    new Major { ID = added, MajorCode = "013", MajorName = "new", MajorType = MajorTypeEnum.Optional },
                    new Major { ID = _first, Remark = "changed" },
                    new Major { ID = _second, MajorName = "renamed" }
                },
                "[0].MajorCode", "[0].MajorName", "[0].MajorType", "[1].Remark", "[2].MajorName");

            await Save(vm, false);

            Assert.AreEqual("013|new|", Text(added));
            Assert.AreEqual("001|one|changed", Text(_first));
            Assert.AreEqual("002|renamed|stored", Text(_second));
        }

        [TestMethod]
        public async Task Child_RowsThatServerCodeReordered_AreMatchedByThePostedId()
        {
            var vm = ChildVm(new[] { new Major { ID = _second, MajorCode = "012" }, new Major { ID = _first, MajorName = "renamed" } }, "[0].MajorName", "[1].MajorCode");
            // the request had the first record at index 0 and the second one at index 1
            vm.FC["Entity.Majors[0].ID"] = new Microsoft.Extensions.Primitives.StringValues(_first.ToString("B").ToUpperInvariant());
            vm.FC["Entity.Majors[1].ID"] = _second.ToString();

            await Save(vm, false);

            Assert.AreEqual("001|renamed|stored", Text(_first));
            Assert.AreEqual("012|two|stored", Text(_second));
        }

        [TestMethod]
        public async Task Child_ARowThatServerCodeRemoved_DoesNotShiftTheOthers()
        {
            var third = Stored("003", "three");
            third.SchoolId = _schoolId;
            using (var dc = Dc())
            {
                dc.Set<Major>().Add(third);
                dc.SaveChanges();
            }
            var vm = ChildVm(new[] { new Major { ID = _second, MajorCode = "012" }, new Major { ID = third.ID, MajorName = "renamed" } }, "[0].Remark", "[1].MajorCode", "[2].MajorName");
            vm.FC["Entity.Majors[0].ID"] = _first.ToString();
            vm.FC["Entity.Majors[1].ID"] = _second.ToString();
            vm.FC["Entity.Majors[2].ID"] = third.ID.ToString();

            await Save(vm, false);

            Assert.AreEqual("012|two|stored", Text(_second));
            Assert.AreEqual("003|renamed|stored", Text(third.ID));
        }

        [TestMethod]
        public async Task Child_FieldNamesInAnyCase_AreMatched()
        {
            var vm = ChildVm(new[] { new Major { ID = _first, MajorCode = "011" }, new Major { ID = _second, MajorName = "renamed" } });
            vm.FC = new Dictionary<string, object> { ["entity.majors[0].majorCode"] = "", ["entity.majors[1].majorName"] = "" };

            await Save(vm, false);

            Assert.AreEqual("011|one|stored", Text(_first));
            Assert.AreEqual("002|renamed|stored", Text(_second));
        }

        [TestMethod]
        public async Task Child_ProtectedMembersOfALaterRow_AreStillNotWritten()
        {
            var vm = ChildVm(new[] { new Major { ID = _first, MajorCode = "011" }, new Major { ID = _second, MajorCode = "012", CreateBy = "mallory", UpdateBy = "mallory" } },
                "[0].MajorCode", "[1].MajorCode", "[1].CreateBy", "[1].UpdateBy", "[1].ID");

            await Save(vm, false);

            var stored = Read(_second);
            Assert.AreEqual("012", stored.MajorCode);
            Assert.AreEqual("alice", stored.CreateBy);
            Assert.AreEqual("bob", stored.UpdateBy);
        }

        [TestMethod]
        public async Task Child_UpdateAllFields_IgnoresTheRecordedFields()
        {
            var vm = ChildVm(new[] { new Major { ID = _first, MajorCode = "011" }, new Major { ID = _second, MajorCode = "012" } }, "[0].MajorCode", "[1].Remark");
            vm.Entity.SchoolCode = "100";

            await Save(vm, false, true);

            Assert.AreEqual("011||", Text(_first));
            Assert.AreEqual("012||", Text(_second));
        }

        // ---- list edit --------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void List_EachRowIsUpdatedWithItsOwnFields()
        {
            var vm = ListVm(new[] { new Major { ID = _first, MajorCode = "011", MajorName = "renamed" }, new Major { ID = _second, MajorCode = "012", Remark = "changed" } },
                "[0].MajorCode", "[0].MajorName", "[1].MajorCode", "[1].Remark");

            vm.UpdateEntityList();

            Assert.AreEqual("011|renamed|stored", Text(_first));
            Assert.AreEqual("012|two|changed", Text(_second));
        }

        [TestMethod]
        public void List_ARowWithoutAnyRecordedField_UsesTheFieldsOfTheFirstRow()
        {
            var vm = ListVm(new[] { new Major { ID = _first, MajorCode = "011" }, new Major { ID = _second, MajorCode = "012" } }, "[0].MajorCode");

            vm.UpdateEntityList();

            Assert.AreEqual("011|one|stored", Text(_first));
            Assert.AreEqual("012|two|stored", Text(_second));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void List_AFileThatOnlyALaterRowCarries_NeedsAReference(bool withReference)
        {
            var (cover, uploaded) = (Guid.NewGuid(), Guid.NewGuid());
            var albums = new[] { new Album { ID = Guid.NewGuid(), Title = "a", CoverId = cover }, new Album { ID = Guid.NewGuid(), Title = "b", CoverId = cover } };
            using (var dc = Dc())
            {
                dc.Set<FileAttachment>().AddRange(new[] { cover, uploaded }.Select(x => new FileAttachment { ID = x, FileName = x + ".png", FileExt = "png", UploadTime = DateTime.Now }));
                dc.Set<Album>().AddRange(albums);
                dc.SaveChanges();
            }
            var wtm = MockWtmContext.CreateWtmContext(Dc(), "bob", dataProtection: ImportUploadRef.Provider, configs: new Configs());
            var vm = new BasePagedListVM<Album, BaseSearcher> { Wtm = wtm };
            vm.EntityList = new List<Album> { new Album { ID = albums[0].ID, Title = "a2" }, new Album { ID = albums[1].ID, Title = "b2", CoverId = uploaded } };
            vm.FC = new Dictionary<string, object> { ["EntityList[0].Title"] = "", ["EntityList[1].Title"] = "", ["EntityList[1].CoverId"] = "" };
            vm.UploadedFileRefs = withReference ? new List<string> { wtm.CreateFileReference(uploaded, FilePurpose.Link) } : new List<string>();

            vm.UpdateEntityList();

            using var check = Dc();
            var stored = albums.Select(x => check.Set<Album>().AsNoTracking().Single(y => y.ID == x.ID)).ToList();
            Assert.AreEqual(withReference, vm.MSD.IsValid);
            Assert.AreEqual(cover, stored[0].CoverId, "the first row did not carry the field");
            Assert.AreEqual(withReference ? uploaded : cover, stored[1].CoverId);
            Assert.AreEqual(withReference ? "a2" : "a", stored[0].Title, "a refusal writes nothing");
        }

        // ---- the fields of a JSON body ---------------------------------------------------------------------------------------------

        private static PostedBody Parse(string json)
        {
            var options = new JsonSerializerOptions(CoreProgram.DefaultJsonOption);
            options.Converters.Add(new BodyConverter());
            return JsonSerializer.Deserialize<PostedBody>(json, options);
        }

        [TestMethod]
        public void Json_EveryObjectOfAnArray_IsRecordedWithItsIndex()
        {
            var names = Parse(@"{""Entity"":{""ID"":""e"",""Majors"":[
                {""ID"":""a"",""MajorCode"":""1""},
                null,
                {""ID"":7,""School"":{""SchoolName"":""x"",""Majors"":[{""Hidden"":1}]},""MajorName"":""2"",""StudentMajors"":[{""StudentId"":1},{""MajorId"":2}],""Remark"":""r""},
                {}
            ],""Title"":""t""},""After"":1}").ProNames;

            CollectionAssert.AreEqual(new[]
            {
                "Entity.ID", "Entity.Majors",
                "Entity.Majors[0].ID", "Entity.Majors[0].MajorCode",
                "Entity.Majors[2].ID", "Entity.Majors[2].School", "Entity.Majors[2].MajorName", "Entity.Majors[2].StudentMajors",
                "Entity.Majors[2].StudentMajors[0].StudentId", "Entity.Majors[2].StudentMajors[1].MajorId", "Entity.Majors[2].Remark",
                "Entity.Title", "After"
            }, names, string.Join(", ", names));
        }

        [TestMethod]
        public void Json_ArraysWithoutObjects_AddOnlyTheirOwnName()
        {
            var names = Parse(@"{""Ids"":[""1"",""2""],""Empty"":[],""Entity"":{""Majors"":[],""Flags"":[true,null,3],""Title"":""t""}}").ProNames;

            CollectionAssert.AreEqual(new[] { "Ids", "Empty", "Entity.Majors", "Entity.Flags", "Entity.Title" }, names, string.Join(", ", names));
        }

        [TestMethod]
        public void Json_AThousandRows_AreAllRecorded()
        {
            var row = "{" + string.Join(",", Enumerable.Range(0, 20).Select(x => $"\"F{x}\":{x}")) + "}";
            var json = "{\"Entity\":{\"Majors\":[" + string.Join(",", Enumerable.Repeat(row, 1000)) + "]}}";

            var names = Parse(json).ProNames;

            Assert.AreEqual(20001, names.Count);
            Assert.AreEqual("Entity.Majors[999].F19", names[^1]);
        }

        [TestMethod]
        [Timeout(10000)]
        [DataRow("5")]
        [DataRow("-1.5")]
        [DataRow("\"text\"")]
        [DataRow("true")]
        [DataRow("false")]
        [DataRow("[]")]
        [DataRow("[5]")]
        [DataRow(@"[{""ID"":""a""}]")]
        public void Json_ABodyThatIsNotAnObject_HasNoFields(string json)
        {
            var body = Parse(json);

            Assert.AreEqual(0, body.ProNames.Count, string.Join(", ", body.ProNames));
            Assert.AreEqual(0, body.RowIds.Count);
        }

        [TestMethod]
        [DataRow("{")]
        [DataRow(@"{""Entity"":{""Majors"":[{""ID"":""a""}")]
        [DataRow("[1")]
        [DataRow("text")]
        public void Json_AnInvalidBody_IsRejected(string json)
        {
            Assert.ThrowsExactly<JsonException>(() => Parse(json));
        }

        // ---- the filter: recorded fields and validation errors ----------------------------------------------------------------------

        private class SchoolApiController : BaseApiController
        {
            [HttpPut]
            public IActionResult Edit(BaseCRUDVM<School> vm) => Ok(vm);
        }

        /// <summary>Runs the filter for a PUT of <paramref name="json"/>; the errors are what model validation reported for the whole object.</summary>
        private (BaseCRUDVM<School> Vm, List<string> Errors) Put(string json, params string[] errors)
        {
            return Put(new BaseCRUDVM<School> { Entity = JsonSerializer.Deserialize<Dictionary<string, School>>(json, CoreProgram.DefaultJsonOption)["Entity"] }, json, "", errors);
        }

        private (BaseCRUDVM<School> Vm, List<string> Errors) Put(BaseCRUDVM<School> vm, string json, string query, params string[] errors)
        {
            var wtm = MockWtmContext.CreateWtmContext(Dc(), "bob");
            var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
            http.Request.Method = "PUT";
            http.Request.Path = "/api/school/edit";
            http.Request.QueryString = new QueryString(query);
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
            http.Items["DONOTUSE_REQUESTBODY"] = json;
            var controller = new SchoolApiController { Wtm = wtm };
            var action = typeof(SchoolApiController).GetMethod(nameof(SchoolApiController.Edit));
            var descriptor = new ControllerActionDescriptor { ActionName = "Edit", ControllerName = "School", ControllerTypeInfo = typeof(SchoolApiController).GetTypeInfo(), MethodInfo = action };
            var context = new ActionContext(http, new RouteData(), descriptor);
            foreach (var error in errors)
            {
                context.ModelState.AddModelError(error, "invalid");
            }
            controller.ControllerContext = new ControllerContext(context);
            new FrameworkFilter().OnActionExecuting(new ActionExecutingContext(context, new List<IFilterMetadata>(), new Dictionary<string, object> { ["vm"] = vm }, controller));
            return (vm, controller.ModelState.Keys.ToList());
        }

        [TestMethod]
        [Timeout(10000)]
        [DataRow("5")]
        [DataRow("\"text\"")]
        [DataRow("[]")]
        public void Filter_ABodyThatIsNotAnObject_AddsNoFields(string json)
        {
            var (vm, errors) = Put(new BaseCRUDVM<School>(), json, "?Entity.SchoolCode=1", "Entity.SchoolCode", "Entity.SchoolName");

            CollectionAssert.AreEqual(new[] { "Entity.SchoolCode" }, vm.FC.Keys.ToList());
            CollectionAssert.AreEqual(new[] { "Entity.SchoolCode" }, errors, "only the error of the posted field is kept");
        }

        [TestMethod]
        public void Json_EachChildRowIsUpdatedWithItsOwnFields()
        {
            var (vm, errors) = Put($@"{{""Entity"":{{""ID"":""{_schoolId}"",""Majors"":[
                {{""ID"":""{_first}"",""MajorCode"":""011"",""Remark"":""changed""}},
                {{""ID"":""{_second}"",""MajorCode"":""012"",""MajorName"":""renamed""}}]}}}}");
            Assert.AreEqual(0, errors.Count, string.Join(", ", errors));
            // server code may change the order before it saves: the ids of the body are recorded, so the rows are still found
            vm.Entity.Majors.Reverse();

            vm.DoEdit();

            Assert.AreEqual("011|one|changed", Text(_first));
            Assert.AreEqual("012|renamed|stored", Text(_second));
        }

        [TestMethod]
        public void Filter_AnErrorOfAFieldThatTheRowCarries_IsKept_AlsoWhenTheFirstRowDoesNotCarryIt()
        {
            var (_, errors) = Put(@"{""Entity"":{""Majors"":[{""MajorCode"":""011""},{""MajorCode"":""012"",""MajorName"":""""}]}}", "Entity.Majors[1].MajorName", "Entity.Majors[0].MajorName");

            CollectionAssert.AreEqual(new[] { "Entity.Majors[1].MajorName" }, errors);
        }

        [TestMethod]
        public void Filter_AnErrorOfAFieldThatTheRowDoesNotCarry_IsRemoved_AlsoWhenTheFirstRowCarriesIt()
        {
            var (_, errors) = Put(@"{""Entity"":{""Majors"":[{""MajorCode"":""x"",""MajorName"":""a""},{""MajorCode"":""012""}]}}", "Entity.Majors[1].MajorName", "Entity.Majors[0].MajorCode", "Entity.SchoolName");

            CollectionAssert.AreEqual(new[] { "Entity.Majors[0].MajorCode" }, errors);
        }

        [TestMethod]
        public void Filter_AnErrorOfARowWithoutAnyRecordedField_IsJudgedByTheFirstRow()
        {
            // a row the request did not describe is written with the fields of the first row, so its errors count for those fields
            var (_, errors) = Put(@"{""Entity"":{""Majors"":[{""MajorCode"":""011""},{}]}}", "Entity.Majors[1].MajorCode", "Entity.Majors[1].MajorName");

            CollectionAssert.AreEqual(new[] { "Entity.Majors[1].MajorCode" }, errors);
        }
    }
}
