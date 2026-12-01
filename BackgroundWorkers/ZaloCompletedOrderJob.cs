using Microsoft.EntityFrameworkCore;
using Serilog;
using WebMVC.Entities;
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
        private const int TwoMonthsDays = 45;
        // Chỉ xét đơn xuất kho sau ngày 30/10/2026
        private static readonly DateTime MinDateCompleted = new DateTime(2026, 09, 30);
        // Chỉ dùng khi test, bỏ comment cùng dòng lọc TestAccountIds trong SendAsync
        // private static readonly List<int> TestAccountIds = new List<int> { 1 };
        // Dừng gửi khi số tin gửi thành công trong tháng hiện tại đạt mức này
        private const int MaxSuccessPerRun = 10000;

        private readonly IServiceScopeFactory _scopeFactory;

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
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = DateTime.Now;
                var nextRun = now.Date + RunAt;
                if (nextRun <= now)
                    nextRun = nextRun.AddDays(1);
                await Task.Delay(nextRun - now, stoppingToken);

                try
                {
                    var (total, success) = await SendAsync(stoppingToken);
                    Log.Information($"ZaloCompletedOrderJob: {total} khách cần gửi, gửi thành công {success} tin");
                }
                catch (Exception ex)
                {
                    Log.Error($"ZaloCompletedOrderJob failed: {ex}");
                }
            }
        }

        // Trả về số khách cần gửi và số tin gửi thành công trong lần chạy này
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
                .Where(x => x.Status == (int)ETransportationStatus.Completed && x.DateCompleted >= MinDateCompleted && x.AccountId != null);
                // Bỏ comment để chỉ quét đơn của các Account trong TestAccountIds khi test
                // .Where(x => TestAccountIds.Contains(x.AccountId.Value));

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
            // Đếm số tin đã gửi thành công trong tháng hiện tại trong ZaloLogs, sang tháng mới đếm lại từ 0
            var templateIds = new List<string> { TemplateOneMonth, TemplateTwoMonths };
            var firstDayOfMonth = new DateTime(today.Year, today.Month, 1);
            var successCount = await unitOfWork.Repository<ZaloLog>().GetQueryable()
                .CountAsync(x => x.Created >= firstDayOfMonth && x.ErrorCode == (int)ResultMessage.Success, stoppingToken);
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
