using WebMVC.Entities.Base;

namespace WebMVC.Entities
{
    public class ZaloLog : BaseEntity
    {
        public int? AccountId { get; set; }
        public int? TransportationId { get; set; }
        public string Phone { get; set; }
        public string TemplateId { get; set; }
        public string TrackingId { get; set; }
        public string TemplateData { get; set; }
        // Mã lỗi Zalo trả về, 0 là gửi thành công; null là lỗi trước khi nhận được phản hồi
        public int? ErrorCode { get; set; }
        public string Response { get; set; }
    }
}
