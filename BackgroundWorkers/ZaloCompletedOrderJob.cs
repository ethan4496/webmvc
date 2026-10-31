using Microsoft.EntityFrameworkCore;
using Serilog;
using WebMVC.Entities;
using WebMVC.Extensions;
using WebMVC.Interfaces;
using WebMVC.Ultilities.Enums;
using Newtonsoft.Json;
using static WebMVC.Services.ZaloAPIService;

namespace WebMVC.BackgroundWorkers
{
    // Chạy lúc 11h30 hằng ngày: với mỗi khách, nếu đơn xuất kho gần nhất được đúng 30 ngày thì gửi ZNS 653683, đúng 60 ngày thì gửi 655032
    public class ZaloCompletedOrderJob : BackgroundService
    {
        private static readonly TimeSpan RunAt = new TimeSpan(11, 30, 0);
        private const string TemplateOneMonth = "653683";
        private const string TemplateTwoMonths = "655032";
        private const int OneMonthDays = 30;
        private const int TwoMonthsDays = 60;
        // Chỉ xét đơn xuất kho sau ngày 30/10/2026
        private static readonly DateTime MinDateCompleted = new DateTime(2026, 09, 30);
        // TODO: chỉ để test, xóa cùng dòng lọc TestAccountIds khi chạy thật
        private static readonly List<int> TestAccountIds = new List<int> { 1 };
        // Mỗi lần chạy dừng lại khi đủ số tin gửi thành công này
        private const int MaxSuccessPerRun = 1000;

        private readonly IServiceScopeFactory _scopeFactory;
        // Không cho 2 lần chạy (theo lịch và nút Admin) gửi cùng lúc, tránh gửi trùng tin
        private readonly SemaphoreSlim _runLock = new SemaphoreSlim(1, 1);

        public ZaloCompletedOrderJob(IServiceScopeFactory scopeFactory)
        {
            _scopeFactory = scopeFactory;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Console.WriteLine(
                "stoppingToken"
            );
            Console.WriteLine(
                JsonConvert.SerializeObject(stoppingToken, Formatting.Indented)
            );
            // TODO: tạm tắt chạy theo lịch 11h30 để chỉ chạy job bằng nút Admin ở màn /transportation, bỏ comment khi chạy thật
            // while (!stoppingToken.IsCancellationRequested)
            // {
            //     var now = DateTime.Now;
            //     var nextRun = now.Date + RunAt;
            //     if (nextRun <= now)
            //         nextRun = nextRun.AddDays(1);
            //     await Task.Delay(nextRun - now, stoppingToken);
            //
            //     try
            //     {
            //         await RunAsync(stoppingToken);
            //     }
            //     catch (Exception ex)
            //     {
            //         Log.Error($"ZaloCompletedOrderJob failed: {ex}");
            //     }
            // }
            await Task.CompletedTask;
        }

        // Trả về số khách cần gửi và số tin gửi thành công trong lần chạy này
        public async Task<(int Total, int Success)> RunAsync(CancellationToken stoppingToken)
        {
            if (!await _runLock.WaitAsync(0, stoppingToken))
                throw new AppException("Job gửi Zalo đang chạy, vui lòng đợi chạy xong");
            try
            {
                return await SendAsync(stoppingToken);
            }
            finally
            {
                _runLock.Release();
            }
        }

        private async Task<(int Total, int Success)> SendAsync(CancellationToken stoppingToken)
        {
            Console.WriteLine("ZaloCompletedOrderJob Start");
            using var scope = _scopeFactory.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var zaloAPIService = scope.ServiceProvider.GetRequiredService<IZaloAPIService>();
            var today = DateTime.Today;
            // Ngày xuất kho của đơn cần gửi, vd hôm nay 02/03 thì đơn 1 tháng là đơn xuất kho ngày 31/01
            var oneMonthDate = today.AddDays(-OneMonthDays);
            var twoMonthsDate = today.AddDays(-TwoMonthsDays);

            var completedTransportations = unitOfWork.Repository<Transportation>().GetQueryable()
                .Where(x => x.Status == (int)ETransportationStatus.Completed && x.DateCompleted >= MinDateCompleted && x.AccountId != null)
                .Where(x => TestAccountIds.Contains(x.AccountId.Value)); // TODO: chỉ để test, xóa dòng này khi chạy thật

            // Mỗi khách chỉ xét đơn xuất kho gần nhất, nên 1 khách nhận tối đa 1 tin/ngày
            var latestByCustomer = from transportation in completedTransportations
                                   group transportation by transportation.AccountId into g
                                   select new { AccountId = g.Key, DateCompleted = g.Max(x => x.DateCompleted) };

            var orders = await (from latest in latestByCustomer
                                where (latest.DateCompleted >= oneMonthDate && latest.DateCompleted < oneMonthDate.AddDays(1))
                                    || (latest.DateCompleted >= twoMonthsDate && latest.DateCompleted < twoMonthsDate.AddDays(1))
                                join transportation in completedTransportations
                                    on new { latest.AccountId, latest.DateCompleted } equals new { transportation.AccountId, transportation.DateCompleted }
                                join account in unitOfWork.Repository<Account>().GetQueryable() on transportation.AccountId equals account.Id
                                select new
                                {
                                    AccountId = account.Id,
                                    TransportationId = transportation.Id,
                                    transportation.Barcode,
                                    transportation.DateCompleted,
                                    account.Username,
                                    account.FullName,
                                    account.Phone
                                }).ToListAsync(stoppingToken);

            // Các đơn cùng phiếu xuất kho có cùng DateCompleted, lấy đơn có Id lớn nhất
            var latestOrders = orders
                .GroupBy(x => x.AccountId)
                .Select(g => g.OrderByDescending(x => x.TransportationId).First())
                .ToList();

            Log.Information($"ZaloCompletedOrderJob: {latestOrders.Count} khách cần gửi ngày {today:dd/MM/yyyy}");
            Console.WriteLine(
                "latestOrders"
            );
            Console.WriteLine(
                JsonConvert.SerializeObject(latestOrders, Formatting.Indented)
            );
            // Đếm số tin job đã gửi thành công hôm nay trong ZaloLogs, để chạy lại nhiều lần trong ngày vẫn không vượt giới hạn
            var templateIds = new List<string> { TemplateOneMonth, TemplateTwoMonths };
            var successCount = await unitOfWork.Repository<ZaloLog>().GetQueryable()
                .CountAsync(x => x.ErrorCode == (int)ResultMessage.Success, stoppingToken);
            var sentCount = 0;
            foreach (var order in latestOrders)
            {
                if (successCount >= MaxSuccessPerRun)
                {
                    Log.Information($"ZaloCompletedOrderJob: đã gửi thành công {MaxSuccessPerRun} tin, dừng lại");
                    break;
                }
                if (string.IsNullOrEmpty(order.Phone))
                    continue;
                var customerName = string.IsNullOrEmpty(order.FullName) ? order.Username : order.FullName;
                bool isSuccess;
                if (order.DateCompleted.Value.Date == oneMonthDate)
                {
                    Console.WriteLine(
                        "Phone"
                    );
                    Console.WriteLine(
                        JsonConvert.SerializeObject(order.Phone, Formatting.Indented)
                    );
                    
                    isSuccess = await zaloAPIService.SendMessageTemplate(order.Phone, TemplateOneMonth, new TemplateCompletedOneMonthData
                    {
                        customer_name = customerName,
                        customer_id = $"#{order.AccountId}",
                        order_id = order.Barcode
                    }, order.AccountId, order.TransportationId);
                }
                else
                {
                    isSuccess = await zaloAPIService.SendMessageTemplate(order.Phone, TemplateTwoMonths, new TemplateCompletedTwoMonthsData
                    {
                        customer_name = customerName,
                        order_id = order.Barcode
                    }, order.AccountId, order.TransportationId);
                }
                if (isSuccess)
                {
                    successCount++;
                    sentCount++;
                }
            }
            return (latestOrders.Count, sentCount);
        }
    }
}
