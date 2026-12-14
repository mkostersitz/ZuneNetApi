using Microsoft.AspNetCore.Mvc;
using Zune.Xml.Commerce;

namespace CommerceZuneNet.Controllers
{
    /// <summary>
    /// Zune Pass PC and device registration (commerce.zune.net/v2/{lang}/tuner/...).
    /// The Zune software asks for the registered tuners after sign-in and on the account
    /// pages. There is no Zune Pass, so nothing is registered and register/deregister
    /// simply succeed.
    /// </summary>
    [Route("/{version}/{language}/tuner/{action}")]
    [Route("/{language}/tuner/{action}")]
    [ApiController]
    public class TunerController : ControllerBase
    {
        [HttpPost]
        public ActionResult<GetTunerRegistrationInfoResponse> GetRegistrationInfo()
        {
            return new GetTunerRegistrationInfoResponse();
        }

        [HttpPost]
        public ActionResult<RegisterTunerResponse> Register()
        {
            return new RegisterTunerResponse();
        }

        [HttpPost]
        public ActionResult<DeregisterTunerResponse> Deregister()
        {
            return new DeregisterTunerResponse();
        }
    }
}
