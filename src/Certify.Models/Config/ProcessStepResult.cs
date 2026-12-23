namespace Certify.Models.Config
{
    public class ProcessStepResult
    {
        public bool IsSuccess { get; set; }
        public string? ErrorMessage { get; set; } = string.Empty;
        public object? Result { get; set; }

        public object? SupportingData { get; set; }

        /// <summary>
        /// For a completed certificate request, the URLs of any optional certificates the CA offers for the same order
        /// </summary>
        public System.Collections.Generic.List<string>? OptionalCertificateUris { get; set; }
    }
}
