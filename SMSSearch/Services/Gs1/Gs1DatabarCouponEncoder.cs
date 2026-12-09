using System.Collections.Generic;
using System.Linq;
using System.Text;
using SMS_Search.Models.Gs1;
using SMS_Search.ViewModels.Gs1;

namespace SMS_Search.Services.Gs1
{
    public static class Gs1DatabarCouponEncoder
    {
        public static string Encode(IEnumerable<Gs1ParsedAiViewModel> parsedAis)
        {
            var ais = parsedAis.ToList();
            if (!ais.Any()) return "";

            var mainAi = ais.FirstOrDefault(a => a.Ai == "8110" || a.Ai == "8112");
            if (mainAi == null) return "";

            var subAis = ais.Where(a => a.Ai == "└─").ToList();
            if (!subAis.Any()) return mainAi.RawValue; // Return raw value if no sub AIs available

            var sb = new StringBuilder();

            string GetValue(string title) => subAis.FirstOrDefault(a => a.Title == title)?.RawValue ?? "";

            int GetVli(string value)
            {
                if (string.IsNullOrEmpty(value)) return 0;
                int len = value.Length - 6;
                return len < 0 ? 0 : len;
            }

            string PadVliField(string value)
            {
                if (string.IsNullOrEmpty(value)) return new string('0', 6);
                if (value.Length < 6) return value.PadLeft(6, '0');
                return value;
            }

            string PadFixedNumeric(string value, int length)
            {
                string trimmed = value ?? "";
                if (trimmed.Length > length) return trimmed.Substring(0, length);
                return trimmed.PadLeft(length, '0');
            }

            void AppendValue(string value) => sb.Append(value);

            void AppendVli(int vli) => sb.Append(vli);

            // Base fields
            string primaryCompanyPrefix = PadVliField(GetValue("Primary Company Prefix"));
            AppendVli(GetVli(primaryCompanyPrefix));
            AppendValue(primaryCompanyPrefix);

            AppendValue(PadFixedNumeric(GetValue("Offer Code"), 6));

            string saveValue = GetValue("Save Value");
            AppendVli(saveValue.Length);
            AppendValue(saveValue);

            string primaryPurchaseReq = GetValue("Primary Purchase Requirement");
            AppendVli(primaryPurchaseReq.Length);
            AppendValue(primaryPurchaseReq);

            AppendValue(PadFixedNumeric(GetValue("Primary Purchase Requirement Code"), 1));
            AppendValue(PadFixedNumeric(GetValue("Primary Purchase Family Code"), 3));

            // Optional fields
            var dataField0 = GetValue("Data Field 0");
            if (!string.IsNullOrEmpty(dataField0))
            {
                AppendValue("0");
                AppendValue(PadFixedNumeric(dataField0, 2));
            }

            var secondReqCode = GetValue("2nd Additional Purchase Rules Code");
            var secondReq = GetValue("2nd Purchase Requirement");
            var secondReqUnitCode = GetValue("2nd Purchase Requirement Code");
            var secondFamily = GetValue("2nd Purchase Family Code");
            var secondCompanyPrefix = GetValue("2nd Purchase Company Prefix");
            bool hasSecondCompanyPrefix = !string.IsNullOrEmpty(secondCompanyPrefix) && secondCompanyPrefix != "N/A";
            if (!string.IsNullOrEmpty(secondReqCode) ||
                !string.IsNullOrEmpty(secondReq) ||
                !string.IsNullOrEmpty(secondReqUnitCode) ||
                !string.IsNullOrEmpty(secondFamily) ||
                hasSecondCompanyPrefix)
            {
                AppendValue("1");
                AppendValue(PadFixedNumeric(secondReqCode, 1));

                AppendVli(secondReq.Length);
                AppendValue(secondReq);

                AppendValue(PadFixedNumeric(secondReqUnitCode, 1));
                AppendValue(PadFixedNumeric(secondFamily, 3));

                if (!hasSecondCompanyPrefix)
                {
                    AppendVli(9);
                }
                else
                {
                    string paddedSecondPrefix = PadVliField(secondCompanyPrefix);
                    AppendVli(GetVli(paddedSecondPrefix));
                    AppendValue(paddedSecondPrefix);
                }
            }

            var thirdReq = GetValue("3rd Purchase Requirement");
            var thirdReqUnitCode = GetValue("3rd Purchase Requirement Code");
            var thirdFamily = GetValue("3rd Purchase Family Code");
            var thirdCompanyPrefix = GetValue("3rd Purchase Company Prefix");
            bool hasThirdCompanyPrefix = !string.IsNullOrEmpty(thirdCompanyPrefix) && thirdCompanyPrefix != "N/A";
            if (!string.IsNullOrEmpty(thirdReq) ||
                !string.IsNullOrEmpty(thirdReqUnitCode) ||
                !string.IsNullOrEmpty(thirdFamily) ||
                hasThirdCompanyPrefix)
            {
                AppendValue("2");
                AppendVli(thirdReq.Length);
                AppendValue(thirdReq);

                AppendValue(PadFixedNumeric(thirdReqUnitCode, 1));
                AppendValue(PadFixedNumeric(thirdFamily, 3));

                if (!hasThirdCompanyPrefix)
                {
                    AppendVli(9);
                }
                else
                {
                    string paddedThirdPrefix = PadVliField(thirdCompanyPrefix);
                    AppendVli(GetVli(paddedThirdPrefix));
                    AppendValue(paddedThirdPrefix);
                }
            }

            var expDate = GetValue("Expiration Date");
            if (!string.IsNullOrEmpty(expDate))
            {
                AppendValue("3");
                AppendValue(expDate.PadRight(6, '0').Substring(0, 6));
            }

            var startDate = GetValue("Start Date");
            if (!string.IsNullOrEmpty(startDate))
            {
                AppendValue("4");
                AppendValue(startDate.PadRight(6, '0').Substring(0, 6));
            }

            var serialNumber = GetValue("Serial Number");
            if (!string.IsNullOrEmpty(serialNumber))
            {
                AppendValue("5");
                string paddedSerial = PadVliField(serialNumber);
                AppendVli(GetVli(paddedSerial));
                AppendValue(paddedSerial);
            }

            var retailer = GetValue("Retailer Company Prefix / GLN");
            if (!string.IsNullOrEmpty(retailer))
            {
                AppendValue("6");
                string paddedRetailer = PadVliField(retailer);
                AppendVli(GetVli(paddedRetailer));
                AppendValue(paddedRetailer);
            }

            var saveValueCode = GetValue("Save Value Code");
            var appliesTo = GetValue("Applies to Which Item");
            var storeCoupon = GetValue("Store Coupon");
            var dontMultiply = GetValue("Don't Multiply Flag");
            if (!string.IsNullOrEmpty(saveValueCode) ||
                !string.IsNullOrEmpty(appliesTo) ||
                !string.IsNullOrEmpty(storeCoupon) ||
                !string.IsNullOrEmpty(dontMultiply))
            {
                AppendValue("9");
                AppendValue(PadFixedNumeric(saveValueCode, 1));
                AppendValue(PadFixedNumeric(appliesTo, 1));
                AppendValue(PadFixedNumeric(storeCoupon, 1));
                AppendValue(PadFixedNumeric(dontMultiply, 1));
            }

            return sb.ToString();
        }
    }
}
