using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Net;
using WebMVC.Interfaces;
using WebMVC.Models.Requests.Creates;
using WebMVC.Models.Requests.Searchs;
using WebMVC.Models.Requests.Updates;
using WebMVC.Models.Responses;
using WebMVC.Models.ViewModels;
using WebMVC.Ultilities;
using WebMVC.Ultilities.Enums;

namespace WebMVC.Controllers
{
    [WebRoleFilter(true)]
    [Authorize]
    public class BigPackageController : Controller
    {
        private readonly IBigPackageService _bigPackageService;
        private readonly IWarehouseService _warehouseService;
        int pageSize = 20;
        public BigPackageController(IBigPackageService bigPackageService, IWarehouseService warehouseService)
        {
            _bigPackageService = bigPackageService;
            _warehouseService = warehouseService;
        }
        [Route("big-package")]
        public async Task<IActionResult> Index()
        {
            var data = await _bigPackageService.GetPaging(new BigPackageSearch { PageIndex = 1, PageSize = pageSize });
            ViewBag.TotalPages = data.TotalPage;
            ViewBag.PageSize = pageSize;
            ViewBag.CurrentPage = 1;
            return View(data.Items);
        }
        [Route("report-package")]
        public async Task<IActionResult> Report()
        {
            var data = await _bigPackageService.GetPagingReport(new BigPackageSearch { PageIndex = 1, PageSize = pageSize });
            ViewBag.TotalPages = data.TotalPage;
            ViewBag.PageSize = pageSize;
            ViewBag.CurrentPage = 1;
            var warehouses = await _warehouseService.GetWarehousesByType((int)EWarehouseType.Shipping);
            var model = new BigPackageReportViewModel
            {
                Items = data.Items,
                Warehouses = warehouses
            };
            return View(model);
        }

        [HttpGet]
        public async Task<IActionResult> GetBigPackagePaging(BigPackageSearch search)
        {
            search.PageSize = pageSize;
            var data = await _bigPackageService.GetPaging(search);
            ViewBag.CurrentPage = search.PageIndex;
            ViewBag.PageSize = search.PageSize;
            ViewBag.TotalPages = data.TotalPage;
            return PartialView("_BigPackageTable", data.Items);
        }

        [HttpGet]
        public async Task<IActionResult> GetBigPackagePagingReport(BigPackageSearch search)
        {
            search.PageSize = pageSize;
            var data = await _bigPackageService.GetPagingReport(search);
            ViewBag.CurrentPage = search.PageIndex;
            ViewBag.PageSize = search.PageSize;
            ViewBag.TotalPages = data.TotalPage;
            return PartialView("_BigPackageReportTable", data.Items);
        }

        [HttpGet]
        public async Task<IActionResult> ExportReport(BigPackageSearch search)
        {
            search.PageIndex = 1;
            search.PageSize = int.MaxValue;
            var data = await _bigPackageService.GetPagingReport(search);
            var result = data.Items;

            using (var workbook = new XLWorkbook())
            {
                var worksheet = workbook.Worksheets.Add("Data");

                worksheet.Cell(1, 1).Value = "Mã bao";
                worksheet.Cell(1, 2).Value = "Đối tác";
                worksheet.Cell(1, 3).Value = "Số kiện";
                worksheet.Cell(1, 4).Value = "Trọng lượng";
                worksheet.Cell(1, 5).Value = "Số khối";
                worksheet.Cell(1, 6).Value = "Chi phí";
                worksheet.Cell(1, 7).Value = "Doanh số";
                worksheet.Cell(1, 8).Value = "Lợi nhuận thuần";
                worksheet.Cell(1, 9).Value = "Ngày tạo";
                worksheet.Cell(1, 10).Value = "Trạng thái";

                int row = 2;
                foreach (var item in result)
                {
                    worksheet.Cell(row, 1).Value = item.Name;
                    worksheet.Cell(row, 2).Value = item.Partner;
                    worksheet.Cell(row, 3).Value = item.Quantity;
                    worksheet.Cell(row, 4).Value = item.Weight;
                    worksheet.Cell(row, 5).Value = item.Volume;
                    worksheet.Cell(row, 6).Value = item.TotalExpense.GetValueOrDefault();
                    worksheet.Cell(row, 7).Value = item.Total.GetValueOrDefault();
                    worksheet.Cell(row, 8).Value = item.Total.GetValueOrDefault() - item.TotalExpense.GetValueOrDefault();
                    worksheet.Cell(row, 9).Value = item.Created.ToString("dd/MM/yyyy HH:mm");
                    worksheet.Cell(row, 10).Value = item.StatusName;
                    row++;
                }

                worksheet.Columns().AdjustToContents();

                using (var stream = new MemoryStream())
                {
                    workbook.SaveAs(stream);
                    stream.Seek(0, SeekOrigin.Begin);
                    return File(stream.ToArray(),
                        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                        "loi-nhuan.xlsx");
                }
            }
        }

        [HttpGet]
        [Route("big-package/{id}", Name = "big-package-detail")]
        public async Task<IActionResult> Detail(int id)
        {
            var data = await _bigPackageService.GetById(id);
            var warehouses = await _warehouseService.GetWarehousesByType((int)EWarehouseType.Shipping);
            ViewBag.Warehouses = warehouses;
            return View(data);
        }

        [HttpGet]
        [Route("report-package/{id}", Name = "report-package-detail")]
        public async Task<IActionResult> DetailReport(int id)
        {
            var data = await _bigPackageService.GetById(id);
            var warehouses = await _warehouseService.GetWarehousesByType((int)EWarehouseType.Shipping);
            ViewBag.Warehouses = warehouses;
            return View(data);
        }

        [HttpPost]
        public async Task<ApiResponse> CreateExpense([FromBody] CreateExpenseRequest request)
        {
            await _bigPackageService.CreateExpense(request);
            return new ApiResponse
            {
                Message = "Thêm chi phí thành công",
                StatusCode = (int)HttpStatusCode.OK,
                Type = (int)EApiResponseType.Success
            };
        }

        [HttpPut]
        public async Task<ApiResponse> UpdateExpense([FromQuery] int id, [FromBody] UpdateExpenseRequest request)
        {
            await _bigPackageService.UpdateExpense(id, request);
            return new ApiResponse
            {
                Message = "Cập nhật chi phí thành công",
                StatusCode = (int)HttpStatusCode.OK,
                Type = (int)EApiResponseType.Success
            };
        }

        [HttpDelete]
        public async Task<ApiResponse> DeleteExpense([FromQuery] int id)
        {
            await _bigPackageService.DeleteExpense(id);
            return new ApiResponse
            {
                Message = "Xóa chi phí thành công",
                StatusCode = (int)HttpStatusCode.OK,
                Type = (int)EApiResponseType.Success
            };
        }

        [HttpPut]
        public async Task<ApiResponse> Update([FromQuery] int id, [FromBody] UpdateBigPackageRequest request)
        {
            await _bigPackageService.Update(id, request);
            return new ApiResponse
            {
                Message = "Cập nhật thành công",
                StatusCode = (int)HttpStatusCode.OK,
                Type = (int)EApiResponseType.Success
            };
        }

        [WebRoleFilter(true, (int)ERoleId.Sale, (int)ERoleId.TQWarehouseStaff, (int)ERoleId.VNWarehouseStaff, (int)ERoleId.Manager)]
        [HttpDelete]
        public async Task<ApiResponse> DeleteSelected([FromBody] List<int> ids)
        {
            await _bigPackageService.DeleteSelected(ids);
            return new ApiResponse
            {
                Message = "Xóa thành công",
                StatusCode = (int)HttpStatusCode.OK,
                Type = (int)EApiResponseType.Success
            };
        }

        [WebRoleFilter(true, (int)ERoleId.Sale, (int)ERoleId.TQWarehouseStaff, (int)ERoleId.VNWarehouseStaff, (int)ERoleId.Manager)]
        [HttpDelete]
        public async Task<ApiResponse> DeleteFilterd([FromBody] BigPackageSearch search)
        {
            await _bigPackageService.DeleteFilterd(search);
            return new ApiResponse
            {
                Message = "Xóa thành công",
                StatusCode = (int)HttpStatusCode.OK,
                Type = (int)EApiResponseType.Success
            };
        }

        #region Json data
        [HttpGet]
        public async Task<IActionResult> Paging(BigPackageSearch search)
        {
            var data = await _bigPackageService.GetPaging(search);
            return Json(data);
        }
        #endregion
    }
}
