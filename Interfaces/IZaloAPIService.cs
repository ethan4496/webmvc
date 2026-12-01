using WebMVC.Entities;
using WebMVC.Services;

namespace WebMVC.Interfaces
{
    public interface IZaloAPIService
    {
        Task<ZaloAPI> GetByKeyCode(string code);
        Task GetTokenFromCode();
        Task SendMessage(string phone, string templateId, ZaloAPIService.TemplateData template);
        Task SendMessageOutStock(string phone, string templateId, ZaloAPIService.TemplateOutStockData template);
        Task<ZaloAPIService.ResendZaloResult> ResendByTransportationIds(List<int> transportationIds);
        Task<bool> SendMessageTemplate<T>(string phone, string templateId, T template, int? accountId = null, int? transportationId = null);
        Task<bool> Update(int id, string key, string value);
    }
}
