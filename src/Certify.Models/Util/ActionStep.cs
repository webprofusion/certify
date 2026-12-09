using System.Collections.Generic;

namespace Certify.Models
{
    public class ActionStep
    {
        /// <summary>
        /// Key of the step the hub answers with when a deployment task was started on an instance but had not finished
        /// by the time the hub stopped waiting. The task carries on, and its outcome is stored against the task.
        /// </summary>
        public const string TaskStillRunningKey = "TaskStillRunning";

        public string Title { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool HasError { get; set; }
        public bool HasWarning { get; set; }
        public List<ActionStep>? Substeps { get; set; }
        public string Key { get; set; } = string.Empty;

        /// <summary>
        /// Optional object result of the action
        /// </summary>
        public object? ObjectResult { get; set; }

        public ActionStep() { }
        public ActionStep(string title, string description, bool hasError)
        {
            Title = title;
            Description = description;
            HasError = hasError;
        }

        public ActionStep(string category, string title, string description)
        {
            Title = title;
            Description = description;
            Category = category;
        }

        public ActionStep(string key, string category, string title, string description, bool hasError, bool hasWarning)
        {
            Key = key;
            Title = title;
            Description = description;
            Category = category;
            HasError = hasError;
            HasWarning = hasWarning;
        }
    }
}
