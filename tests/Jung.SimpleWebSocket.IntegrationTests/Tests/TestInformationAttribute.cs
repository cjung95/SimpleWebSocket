// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.


namespace Jung.SimpleWebSocket.IntegrationTests.Tests
{
    [AttributeUsage(AttributeTargets.Class)]
    internal class TestInformationAttribute : Attribute
    {
        public string Role { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;

        /// <summary>
        /// Only warnings and errors go to the log. For long-running procedures that would fill the log file otherwise.
        /// </summary>
        public bool QuietLogging { get; set; }
    }
}