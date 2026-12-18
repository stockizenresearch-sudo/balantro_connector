using System;
using System.Collections.Generic;
using System.Linq;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.15: the rules of the two delete confirmation windows, in one place (tested without a window). Nothing here deletes.
    ///  - Current year delete: the financial year typed exactly (e.g. 2024-2025).
    ///  - All data delete: FULL DELETE and the Tally company name, both typed exactly.
    ///  - Anything in Blocking (from the preview: rights to see the table definitions, foreign keys, triggers, the audit log,
    ///    another action running) keeps the inputs and the button disabled - and the window now SAYS so next to the input
    ///    (until 1.7.14 the reason was only at the end of the long preview text, so the input looked disabled for no reason).
    /// </summary>
    public static class DeleteConfirm
    {
        public static bool YearOk(IList<string> blocking, string typed, string strYear)
        {
            return (blocking == null || blocking.Count == 0) && !string.IsNullOrEmpty(strYear) && (typed ?? "").Trim() == strYear;
        }

        public static bool FullOk(IList<string> blocking, string typedWords, string typedCompany, string company)
        {
            return (blocking == null || blocking.Count == 0) && (typedWords ?? "").Trim() == Connector.FullDeleteWords &&
                   !string.IsNullOrWhiteSpace(company) && (typedCompany ?? "").Trim() == company.Trim();
        }

        /// <summary>the line shown under an input: what is still missing, or that the button is now enabled</summary>
        public static string YearHint(IList<string> blocking, string typed, string strYear)
        {
            if (blocking != null && blocking.Count > 0) return BlockedText(blocking);
            if (YearOk(blocking, typed, strYear)) return "✔ The year matches. Delete is enabled (a last Yes / No question follows).";
            return (typed ?? "").Trim() == "" ? "Type " + strYear + " to enable Delete." : "✖ Not the year " + strYear + " (type it exactly, e.g. 2024-2025, not 24-25).";
        }

        public static string FullHint(IList<string> blocking, string typedWords, string typedCompany, string company)
        {
            if (blocking != null && blocking.Count > 0) return BlockedText(blocking);
            if (FullOk(blocking, typedWords, typedCompany, company)) return "✔ Both texts match. The button is enabled (a last Yes / No question follows).";
            var miss = new List<string>();
            if ((typedWords ?? "").Trim() != Connector.FullDeleteWords) miss.Add("type " + Connector.FullDeleteWords + " in capital letters in box 1");
            if ((typedCompany ?? "").Trim() != (company ?? "").Trim()) miss.Add("type the company name exactly in box 2: " + company);
            return "Still needed: " + string.Join("; ", miss) + ".";
        }

        public static string BlockedText(IList<string> blocking)
        {
            return "⛔ Deletion is not possible now, so the confirmation box is disabled:\r\n" + string.Join("\r\n", blocking.Select(b => "  - " + b));
        }
    }
}
