using System.Collections.Generic;

namespace TallySync
{
    /// <summary>GST state codes (first two digits of a GSTIN) and the state names TallyPrime uses.</summary>
    public static class GstStates
    {
        public static readonly Dictionary<string, string> ByCode = new Dictionary<string, string>
        {
            { "01", "Jammu & Kashmir" }, { "02", "Himachal Pradesh" }, { "03", "Punjab" }, { "04", "Chandigarh" }, { "05", "Uttarakhand" },
            { "06", "Haryana" }, { "07", "Delhi" }, { "08", "Rajasthan" }, { "09", "Uttar Pradesh" }, { "10", "Bihar" }, { "11", "Sikkim" },
            { "12", "Arunachal Pradesh" }, { "13", "Nagaland" }, { "14", "Manipur" }, { "15", "Mizoram" }, { "16", "Tripura" }, { "17", "Meghalaya" },
            { "18", "Assam" }, { "19", "West Bengal" }, { "20", "Jharkhand" }, { "21", "Odisha" }, { "22", "Chhattisgarh" }, { "23", "Madhya Pradesh" },
            { "24", "Gujarat" }, { "26", "Dadra & Nagar Haveli and Daman & Diu" }, { "27", "Maharashtra" }, { "29", "Karnataka" }, { "30", "Goa" },
            { "31", "Lakshadweep" }, { "32", "Kerala" }, { "33", "Tamil Nadu" }, { "34", "Puducherry" }, { "35", "Andaman & Nicobar Islands" },
            { "36", "Telangana" }, { "37", "Andhra Pradesh" }, { "38", "Ladakh" }, { "97", "Other Territory" },
        };

        public static string FromGSTIN(string gstin)
        {
            string g = (gstin ?? "").Trim();
            if (g.Length < 2) return "";
            string s;
            return ByCode.TryGetValue(g.Substring(0, 2), out s) ? s : "";
        }
    }
}
