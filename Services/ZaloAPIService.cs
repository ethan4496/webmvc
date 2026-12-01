using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using System.Net;
using System.Text;
using WebMVC.Entities;
using WebMVC.Interfaces;

namespace WebMVC.Services
{
    public class ZaloAPIService : IZaloAPIService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IConfiguration _configuration;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IHttpClientFactory _httpClientFactory;

        // Refresh token đã refresh thất bại, không gọi lại Zalo với token này nữa cho tới khi đổi refresh_token trong bảng ZaloAPIs
        private static string _failedRefreshToken;
        private static readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);

        public ZaloAPIService(IUnitOfWork unitOfWork, IConfiguration configuration, IServiceScopeFactory scopeFactory,
            IHttpClientFactory httpClientFactory)
        {
            _unitOfWork = unitOfWork;
            _configuration = configuration;
            _scopeFactory = scopeFactory;
            _httpClientFactory = httpClientFactory;
        }

        // Ghi DB qua scope riêng để không SaveAsync lẫn các thay đổi đang dở của service gọi vào
        private async Task SaveInNewScope(Func<IUnitOfWork, Task> action)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                await action(unitOfWork);
                await unitOfWork.SaveAsync();
            }
            catch (Exception ex)
            {
                Log.Error($"Zalo: lưu DB thất bại: {ex}");
            }
        }

        public async Task<ZaloAPI> GetByKeyCode(string code)
        {
            return await _unitOfWork.Repository<ZaloAPI>().GetQueryable().FirstOrDefaultAsync(t => t.Key == code);
        }

        public async Task<bool> Update(int id, string key, string value)
        {
            var zaloApi = await _unitOfWork.Repository<ZaloAPI>().GetQueryable().SingleOrDefaultAsync(t => t.Id == id);
            zaloApi.Key = key;
            zaloApi.Value = value;
            _unitOfWork.Repository<ZaloAPI>().Update(zaloApi, DateTime.Now, 0);
            return true;
        }

        public async Task SendMessage(string phone, string templateId, TemplateData template)
        {
            var webConfig = await _unitOfWork.Repository<WebConfiguration>().GetQueryable().SingleOrDefaultAsync(x => x.Id == 1);
            if (webConfig?.IsSendZaloOA != true)
                return;
            try
            {
                var data = new RootData();
                data.template_id = templateId;
                data.phone = "84" + phone.Remove(0, 1);
                data.template_data = template;
                data.tracking_id = Guid.NewGuid().ToString();
                var datastr = JsonConvert.SerializeObject(data);
                await SendZalo(datastr);
            }
            catch
            {

            }

        }

        public async Task SendMessageOutStock(string phone, string templateId, TemplateOutStockData template)
        {
            var webConfig = await _unitOfWork.Repository<WebConfiguration>().GetQueryable().SingleOrDefaultAsync(x => x.Id == 1);
            if (webConfig?.IsSendZaloOA != true)
                return;
            try
            {
                var data = new RootOutStockData();
                data.template_id = templateId;
                data.phone = "84" + phone.Remove(0, 1);
                data.template_data = template;
                data.tracking_id = Guid.NewGuid().ToString();
                var datastr = JsonConvert.SerializeObject(data);
                await SendZalo(datastr);
            }
            catch
            {

            }

        }

        // Gửi ZNS và ghi kết quả vào ZaloLogs, trả về true nếu Zalo báo gửi thành công
        public async Task<bool> SendMessageTemplate<T>(string phone, string templateId, T template, int? accountId = null, int? transportationId = null)
        {
            var webConfig = await _unitOfWork.Repository<WebConfiguration>().GetQueryable().SingleOrDefaultAsync(x => x.Id == 1);
            if (webConfig?.IsSendZaloOA != true)
                return false;
            var data = new RootTemplateData<T>();
            data.template_id = templateId;
            data.template_data = template;
            data.tracking_id = Guid.NewGuid().ToString();
            var log = new ZaloLog
            {
                AccountId = accountId,
                TransportationId = transportationId,
                Phone = phone,
                TemplateId = templateId,
                TrackingId = data.tracking_id,
                TemplateData = JsonConvert.SerializeObject(template)
            };
            try
            {
                data.phone = "84" + phone.Remove(0, 1);
                var datastr = JsonConvert.SerializeObject(data);
                var result = await SendTemplateByDbToken(datastr);
                log.ErrorCode = JsonConvert.DeserializeObject<RootMessage>(result)?.error;
                log.Response = result;
            }
            catch (Exception ex)
            {
                log.Response = ex.Message;
            }
            await SaveInNewScope(unitOfWork => unitOfWork.Repository<ZaloLog>().Add(log, DateTime.Now, 0));
            return log.ErrorCode == (int)ResultMessage.Success;
        }

        // Gửi lại tin ZNS cho các đơn: dùng lại template và dữ liệu của lần gửi gần nhất trong ZaloLogs,
        // số điện thoại lấy theo tài khoản hiện tại (phòng trường hợp đã sửa số), bỏ qua đơn đã từng gửi thành công
        public async Task<ResendZaloResult> ResendByTransportationIds(List<int> transportationIds)
        {
            var result = new ResendZaloResult();
            var logs = await _unitOfWork.Repository<ZaloLog>().GetQueryable()
                .Where(x => x.TransportationId != null && transportationIds.Contains(x.TransportationId.Value))
                .ToListAsync();
            foreach (var transportationId in transportationIds.Distinct())
            {
                var transportationLogs = logs.Where(x => x.TransportationId == transportationId).ToList();
                if (!transportationLogs.Any())
                {
                    result.NoLog.Add(transportationId);
                    continue;
                }
                if (transportationLogs.Any(x => x.ErrorCode == (int)ResultMessage.Success))
                {
                    result.AlreadySent.Add(transportationId);
                    continue;
                }
                var lastLog = transportationLogs.OrderByDescending(x => x.Id).First();
                var account = lastLog.AccountId == null ? null
                    : await _unitOfWork.Repository<Account>().GetQueryable().SingleOrDefaultAsync(x => x.Id == lastLog.AccountId);
                var phone = string.IsNullOrEmpty(account?.Phone) ? lastLog.Phone : account.Phone;
                var isSuccess = await SendMessageTemplate(phone, lastLog.TemplateId, JObject.Parse(lastLog.TemplateData), lastLog.AccountId, transportationId);
                if (isSuccess)
                    result.Success.Add(transportationId);
                else
                    result.Failed.Add(transportationId);
            }
            return result;
        }

        // AsNoTracking để luôn đọc giá trị mới nhất trong DB, không lấy bản cũ DbContext đang giữ
        private async Task<string> GetDbTokenValue(string key)
        {
            var zaloApi = await _unitOfWork.Repository<ZaloAPI>().GetQueryable().AsNoTracking().FirstOrDefaultAsync(x => x.Key == key);
            return zaloApi?.Value;
        }

        private async Task<string> SendTemplateByDbToken(string datastr)
        {
            var accessToken = await GetDbTokenValue("access_token");
            var result = await PostTemplate(datastr, accessToken);
            var message = JsonConvert.DeserializeObject<RootMessage>(result);
            if (message != null && (message.error == (int)ResultMessage.TokenInvalid || message.error == (int)ResultMessage.AccessTokenInvalid)
                && await RefreshDbToken(accessToken))
            {
                result = await PostTemplate(datastr, await GetDbTokenValue("access_token"));
            }
            return result;
        }

        private async Task<string> PostTemplate(string datastr, string accessToken)
        {
            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://business.openapi.zalo.me/message/template");
            request.Headers.TryAddWithoutValidation("access_token", accessToken);
            request.Content = new StringContent(datastr, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }

        // Lấy access token mới bằng refresh_token trong bảng ZaloAPIs khi Zalo báo access token hết hạn,
        // AppId và AppSecret lấy từ appsettings (section Zalo)
        private async Task<bool> RefreshDbToken(string expiredAccessToken)
        {
            await _refreshLock.WaitAsync();
            try
            {
                // Lượt gửi khác đã refresh xong trong lúc chờ thì dùng luôn token mới
                if (await GetDbTokenValue("access_token") != expiredAccessToken)
                    return true;
                var refreshToken = await GetDbTokenValue("refresh_token");
                if (string.IsNullOrEmpty(refreshToken) || refreshToken == _failedRefreshToken)
                    return false;

                var client = _httpClientFactory.CreateClient();
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth.zaloapp.com/v4/oa/access_token");
                request.Headers.TryAddWithoutValidation("secret_key", _configuration["Zalo:AppSecret"]);
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["refresh_token"] = refreshToken,
                    ["app_id"] = _configuration["Zalo:AppId"],
                    ["grant_type"] = "refresh_token"
                });
                using var response = await client.SendAsync(request);
                var result = await response.Content.ReadAsStringAsync();
                var token = JsonConvert.DeserializeObject<RootToken>(result);
                if (string.IsNullOrEmpty(token?.access_token) || string.IsNullOrEmpty(token.refresh_token))
                {
                    _failedRefreshToken = refreshToken;
                    Log.Error($"Zalo: refresh token thất bại: {result}");
                    return false;
                }

                // refresh_token của Zalo chỉ dùng được 1 lần nên phải lưu ngay token mới vào DB
                await SaveInNewScope(async unitOfWork =>
                {
                    var tokens = await unitOfWork.Repository<ZaloAPI>().GetQueryable().Where(x => x.Key == "access_token" || x.Key == "refresh_token").ToListAsync();
                    foreach (var item in tokens)
                    {
                        item.Value = item.Key == "access_token" ? token.access_token : token.refresh_token;
                        unitOfWork.Repository<ZaloAPI>().Update(item, DateTime.Now, 0);
                    }
                });
                Log.Information("Zalo: đã refresh access token");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"Zalo: refresh token thất bại: {ex}");
                return false;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        public async Task GetTokenFromCode()
        {

            var key = await GetByKeyCode("secret_key");
            var code = await GetByKeyCode("code");
            var appId = await GetByKeyCode("app_id");
            var codeVerifier = await GetByKeyCode("code_verifier");

            var url = "https://oauth.zaloapp.com/v4/oa/access_token";

            WebHeaderCollection aPIHeaderValues = new WebHeaderCollection();
            aPIHeaderValues.Add("secret_key", key.Value.Trim());

            ServicePointManager.Expect100Continue = true;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls
                   | SecurityProtocolType.Tls11
                   | SecurityProtocolType.Tls12
                   | SecurityProtocolType.Ssl3;

            var httpRequest = (HttpWebRequest)WebRequest.Create(url);
            httpRequest.Method = "POST";
            httpRequest.Headers.Add(aPIHeaderValues);

            httpRequest.ContentType = "application/x-www-form-urlencoded";


            var data = @"code=" + code.Value.Trim() + "&app_id=" + appId.Value.Trim() + "&grant_type=authorization_code&code_verifier=" + codeVerifier.Value.Trim() + "";

            byte[] dataStream = Encoding.UTF8.GetBytes(data);



            using (var streamWriter = new StreamWriter(httpRequest.GetRequestStream()))
            {
                streamWriter.Write(data);
            }

            var httpResponse = (HttpWebResponse)httpRequest.GetResponse();
            using (var streamReader = new StreamReader(httpResponse.GetResponseStream()))
            {
                var result = streamReader.ReadToEnd();

                if (httpResponse.StatusCode == HttpStatusCode.OK)
                {
                    var tokennn = JsonConvert.DeserializeObject<RootToken>(result);

                    var access_token = await GetByKeyCode("access_token");

                    var refresh_token = await GetByKeyCode("refresh_token");

                    await Update(access_token.Id, access_token.Key, tokennn.access_token);
                    await Update(refresh_token.Id, refresh_token.Key, tokennn.refresh_token);
                }
            }
        }

        private async Task<string> SendZalo(string datastr)
        {
            var token = await GetByKeyCode("access_token");

            var url = "https://business.openapi.zalo.me/message/template";

            WebHeaderCollection aPIHeaderValues = new WebHeaderCollection();
            aPIHeaderValues.Add("access_token", token.Value);


            var httpRequest = (HttpWebRequest)WebRequest.Create(url);
            httpRequest.Method = "POST";
            httpRequest.Headers.Add(aPIHeaderValues);

            httpRequest.ContentType = "application/json";

            using (var streamWriter = new StreamWriter(httpRequest.GetRequestStream()))
            {
                streamWriter.Write(datastr);
            }

            var httpResponse = (HttpWebResponse)httpRequest.GetResponse();
            using (var streamReader = new StreamReader(httpResponse.GetResponseStream()))
            {
                var result = streamReader.ReadToEnd();

                var message = JsonConvert.DeserializeObject<RootMessage>(result);


                if (message != null && (message.error == (int)ResultMessage.TokenInvalid || message.error == (int)ResultMessage.AccessTokenInvalid))
                {
                    var success = await GetTokenFromRefeshTokenAsync();
                    if (success == "success")
                    {
                        return await SendZalo(datastr);
                    }
                }
                return result;
            }
        }

        private async Task<string> GetTokenFromRefeshTokenAsync()
        {
            try
            {
                var success = "";
                var key = await GetByKeyCode("secret_key");
                var refresh_token = await GetByKeyCode("refresh_token");
                var appId = await GetByKeyCode("app_id");
                var codeVerifier = await GetByKeyCode("code_verifier");

                var url = "https://oauth.zaloapp.com/v4/oa/access_token";

                WebHeaderCollection aPIHeaderValues = new WebHeaderCollection();
                aPIHeaderValues.Add("secret_key", key.Value.Trim());

                ServicePointManager.Expect100Continue = true;
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls
                       | SecurityProtocolType.Tls11
                       | SecurityProtocolType.Tls12
                       | SecurityProtocolType.Ssl3;

                var httpRequest = (HttpWebRequest)WebRequest.Create(url);
                httpRequest.Method = "POST";
                httpRequest.Headers.Add(aPIHeaderValues);

                httpRequest.ContentType = "application/x-www-form-urlencoded";


                var data = @"refresh_token=" + refresh_token.Value.Trim() + "&app_id=" + appId.Value.Trim() + "&grant_type=refresh_token&code_verifier=" + codeVerifier.Value.Trim()
                    + "";

                byte[] dataStream = Encoding.UTF8.GetBytes(data);

                using (var streamWriter = new StreamWriter(httpRequest.GetRequestStream()))
                {
                    streamWriter.Write(data);
                }

                var httpResponse = (HttpWebResponse)httpRequest.GetResponse();
                using (var streamReader = new StreamReader(httpResponse.GetResponseStream()))
                {
                    var result = streamReader.ReadToEnd();

                    if (httpResponse.StatusCode == HttpStatusCode.OK)
                    {
                        var token = JsonConvert.DeserializeObject<RootToken>(result);

                        if (!string.IsNullOrEmpty(token.access_token) && !string.IsNullOrEmpty(token.refresh_token))
                        {
                            var access_tokennew = await GetByKeyCode("access_token");

                            var refresh_tokennew = await GetByKeyCode("refresh_token");

                            await Update(access_tokennew.Id, access_tokennew.Key, token.access_token);
                            await Update(refresh_tokennew.Id, refresh_tokennew.Key, token.refresh_token);
                            // refresh_token của Zalo chỉ dùng được 1 lần nên phải lưu ngay, không chờ service gọi vào SaveAsync
                            await SaveInNewScope(async unitOfWork =>
                            {
                                var tokens = await unitOfWork.Repository<ZaloAPI>().GetQueryable().Where(x => x.Key == "access_token" || x.Key == "refresh_token").ToListAsync();
                                foreach (var item in tokens)
                                {
                                    item.Value = item.Key == "access_token" ? token.access_token : token.refresh_token;
                                }
                            });
                            success = "success";
                        }
                        if (!string.IsNullOrEmpty(token.error_name))
                        {
                            success = "fail";
                        }

                    }
                }
                return success;
            }
            catch
            {
                return "";
            }
        }

        public class RootToken
        {
            public string access_token { get; set; }
            public string refresh_token { get; set; }
            public string expires_in { get; set; }

            public string error_name { get; set; }
            public string error_reason { get; set; }
        }

        public class RootMessage
        {
            public int error { get; set; }
            public string message { get; set; }
        }

        public enum ResultMessage
        {
            Success = 0,
            Error = -100,
            AppInvalid = -101,
            OutQuota = -115,
            TokenInvalid = -124,
            AccessTokenInvalid = -216
        }

        public abstract class BaseRootData
        {
            public string phone { get; set; }
            public string template_id { get; set; }
            public string tracking_id { get; set; }

        }

        public class RootData : BaseRootData
        {
            public TemplateData template_data { get; set; }
        }

        public class RootOutStockData : BaseRootData
        {
            public TemplateOutStockData template_data { get; set; }
        }

        public class RootTemplateData<T> : BaseRootData
        {
            public T template_data { get; set; }
        }

        public class TemplateData
        {
            public string maVanDon { get; set; }
            public string soKien { get; set; }
            public string thoiGian { get; set; }
            public string username { get; set; }
            public string ghiChu { get; set; }
        }

        public class TemplateOutStockData
        {
            public string customer_name { get; set; }
            public string id_phieu { get; set; }
        }

        public class TemplateCompletedOneMonthData
        {
            public string customer_name { get; set; }
            public string customer_id { get; set; }
            public string order_id { get; set; }
        }

        public class TemplateCompletedTwoMonthsData
        {
            public string customer_name { get; set; }
            public string order_id { get; set; }
        }

        public class ResendZaloResult
        {
            public List<int> Success { get; set; } = new List<int>();
            public List<int> Failed { get; set; } = new List<int>();
            // Đơn đã từng gửi thành công nên không gửi lại
            public List<int> AlreadySent { get; set; } = new List<int>();
            // Đơn chưa có lần gửi nào trong ZaloLogs nên không biết gửi template nào
            public List<int> NoLog { get; set; } = new List<int>();
        }
    }
}
