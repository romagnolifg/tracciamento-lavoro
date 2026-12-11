using System;
using System.Collections.Generic;
using System.Text;

namespace Tracciamento_lavoro
{
    public class WorkLogEntry
    {
        public string Code { get; set; } = string.Empty;
        public string Start { get; set; } = string.Empty;
        public string End { get; set; } = string.Empty;
        public string Elapsed { get; set; } = string.Empty;
    }
}
