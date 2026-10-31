
using AutoMapper;
using WebMVC.Entities;
using WebMVC.Models;
using WebMVC.Models.Requests.Creates;
using WebMVC.Models.Requests.Updates;
using WebMVC.Models.Responses;
using WebMVC.Ultilities;

namespace WebMVC.Mappers
{
    public class AutoMapperProfile : Profile
    {
        public AutoMapperProfile()
        {
            CreateMap<Transportation, TransportationResponse>();
            CreateMap<Transportation, TrackingResponse>();
            CreateMap<UpdateTransportationRequest, Transportation>()
                .ForMember(x => x.DateCompleted, opt => opt.Ignore());
            CreateMap<UpdateTransportationAtOutOfStockManageRequest, Transportation>();

            CreateMap<CreateBigPackageRequest, BigPackage>();
            CreateMap<BigPackage, BigPackageResponse>();
            CreateMap<UpdateBigPackageRequest, BigPackage>();

            CreateMap<UpdatePricingRequest, Pricing>();

            CreateMap<Account, AccountResponse>();
            CreateMap<CreateAccountRequest, Account>();
            CreateMap<UpdateAccountRequest, Account>();
            CreateMap<SignUpRequest, Account>();

            CreateMap<OutOfStock, ManageOutOfStockResponse>();
            CreateMap<OutOfStock, OutOfStockResponse>().ReverseMap();

            CreateMap<UpdateWebConfigurationRequest, WebConfiguration>();

        }
    }
}
