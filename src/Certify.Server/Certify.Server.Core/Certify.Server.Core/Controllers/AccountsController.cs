using Certify.Management;
using Certify.Models;
using Microsoft.AspNetCore.Mvc;

namespace Certify.Service.Controllers
{
    [ApiController]
    [Route("api/accounts")]
    public class AccountsController : ControllerBase
    {
        private ICertifyManager _certifyManager;

        public AccountsController(ICertifyManager manager)
        {
            _certifyManager = manager;
        }

        [HttpGet, Route("")]
        public async Task<List<AccountDetails>> GetAccounts()
        {
            return await _certifyManager.GetAccountRegistrations();
        }

        [HttpGet, Route("dnspersist")]
        public async Task<List<Models.Shared.Validation.DnsPersistDirectoryInfo>> GetDnsPersistDirectoryInfo()
        {
            return await _certifyManager.GetDnsPersistDirectoryInfo();
        }

        [HttpPost, Route("")]
        [RestrictedLocalChange]
        public async Task<Models.Config.ActionResult> AddAccount(ContactRegistration registration)
        {
            DebugLog();

            return await _certifyManager.AddAccount(registration);
        }

        [HttpPost, Route("update/{storageKey}")]
        [RestrictedLocalChange]
        public async Task<Models.Config.ActionResult> UpdateAccountContact(string storageKey, [FromBody] ContactRegistration registration)
        {
            DebugLog();
            return await _certifyManager.UpdateAccountContact(storageKey, registration);
        }

        [HttpDelete, Route("remove/{storageKey}/{deactivate}")]
        [RestrictedLocalChange]
        public async Task<Models.Config.ActionResult> RemoveAccount(string storageKey, bool deactivate)
        {
            DebugLog();
            return await _certifyManager.RemoveAccount(storageKey, deactivate);
        }

        public struct keyChange
        {
            public string newKeyPEM { get; set; }
            public string newKeyType { get; set; }
        }

        [HttpPost, Route("changekey/{storageKey}")]
        [RestrictedLocalChange]
        public async Task<Models.Config.ActionResult> ChangeKey(string storageKey, [FromBody] keyChange payload)
        {
            DebugLog();
            return await _certifyManager.ChangeAccountKey(storageKey, payload.newKeyPEM, payload.newKeyType);
        }

        [HttpGet, Route("authorities")]
        public async Task<List<CertificateAuthority>> GetCertificateAuthorities()
        {
            return await _certifyManager.GetCertificateAuthorities();
        }

        [HttpPost, Route("authorities")]
        [RestrictedLocalChange]
        public async Task<Models.Config.ActionResult> UpdateCertificateAuthority(CertificateAuthority certificateAuthority)
        {
            DebugLog();
            return await _certifyManager.UpdateCertificateAuthority(certificateAuthority);
        }

        [HttpDelete, Route("authorities/{id}")]
        [RestrictedLocalChange]
        public async Task<Models.Config.ActionResult> RemoveCertificateAuthority(string id)
        {
            DebugLog();
            return await _certifyManager.RemoveCertificateAuthority(id);
        }
    }
}
