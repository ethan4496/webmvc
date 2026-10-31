using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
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
        private readonly IWebHostEnvironment _env;

        // Token cho SendMessageTemplate lấy từ appsettings (section Zalo), không dùng bảng ZaloAPI.
        // Để static vì service là scoped mà token mới sau khi refresh phải dùng chung cho các lần gửi sau
        private static string _settingsAccessToken;
        private static string _settingsRefreshToken;
        // Refresh token đã refresh thất bại, không gọi lại Zalo với token này nữa cho tới khi đổi token trong appsettings và khởi động lại
        private static string _failedRefreshToken;
        private static readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);

        public ZaloAPIService(IUnitOfWork unitOfWork, IConfiguration configuration, IServiceScopeFactory scopeFactory,
            IHttpClientFactory httpClientFactory, IWebHostEnvironment env)
        {
            _unitOfWork = unitOfWork;
            _configuration = configuration;
            _scopeFactory = scopeFactory;
            _httpClientFactory = httpClientFactory;
            _env = env;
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
                var result = await SendTemplateBySettingsToken(datastr);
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

        private async Task<string> SendTemplateBySettingsToken(string datastr)
        {
            _settingsAccessToken ??= _configuration["Zalo:AccessToken"];
            var accessToken = _settingsAccessToken;
            var result = await PostTemplate(datastr, accessToken);
            var message = JsonConvert.DeserializeObject<RootMessage>(result);
            if (message != null && (message.error == (int)ResultMessage.TokenInvalid || message.error == (int)ResultMessage.AccessTokenInvalid)
                && await RefreshSettingsToken(accessToken))
            {
                result = await PostTemplate(datastr, _settingsAccessToken);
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

        // Lấy access token mới bằng refresh token trong appsettings khi Zalo báo access token hết hạn
        private async Task<bool> RefreshSettingsToken(string expiredAccessToken)
        {
            await _refreshLock.WaitAsync();
            try
            {
                // Lượt gửi khác đã refresh xong trong lúc chờ thì dùng luôn token mới
                if (_settingsAccessToken != expiredAccessToken)
                    return true;
                _settingsRefreshToken ??= _configuration["Zalo:RefreshToken"];
                if (_settingsRefreshToken == _failedRefreshToken)
                    return false;

                var client = _httpClientFactory.CreateClient();
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth.zaloapp.com/v4/oa/access_token");
                request.Headers.TryAddWithoutValidation("secret_key", _configuration["Zalo:AppSecret"]);
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["refresh_token"] = _settingsRefreshToken,
                    ["app_id"] = _configuration["Zalo:AppId"],
                    ["grant_type"] = "refresh_token"
                });
                using var response = await client.SendAsync(request);
                var result = await response.Content.ReadAsStringAsync();
                var token = JsonConvert.DeserializeObject<RootToken>(result);
                if (string.IsNullOrEmpty(token?.access_token) || string.IsNullOrEmpty(token.refresh_token))
                {
                    _failedRefreshToken = _settingsRefreshToken;
                    Log.Error($"Zalo: refresh token thất bại: {result}");
                    return false;
                }

                var oldAccessToken = _settingsAccessToken;
                var oldRefreshToken = _settingsRefreshToken;
                _settingsAccessToken = token.access_token;
                _settingsRefreshToken = token.refresh_token;
                SaveTokensToAppSettings(oldAccessToken, oldRefreshToken, token.access_token, token.refresh_token);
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

        // refresh_token của Zalo chỉ dùng được 1 lần, nên ghi token mới đè vào appsettings.json để khởi động lại vẫn dùng được
        private void SaveTokensToAppSettings(string oldAccessToken, string oldRefreshToken, string newAccessToken, string newRefreshToken)
        {
            try
            {
                var path = Path.Combine(_env.ContentRootPath, "appsettings.json");
                var json = File.ReadAllText(path);
                if (string.IsNullOrEmpty(oldRefreshToken) || !json.Contains(oldRefreshToken))
                {
                    Log.Error("Zalo: không tìm thấy RefreshToken cũ trong appsettings.json, chưa lưu được token mới");
                    return;
                }
                json = json.Replace(oldRefreshToken, newRefreshToken);
                if (!string.IsNullOrEmpty(oldAccessToken))
                    json = json.Replace(oldAccessToken, newAccessToken);
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                Log.Error($"Zalo: lưu token mới vào appsettings.json thất bại: {ex}");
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
    }
}
