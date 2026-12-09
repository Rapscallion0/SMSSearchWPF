using System;
using System.Collections.Generic;
using System.Linq;
using SMS_Search.Models.Gs1;

namespace SMS_Search.Services.Gs1
{
    public class Gs1Parser : IGs1Parser
    {
        public Gs1ParseResult Parse(string barcode, List<Gs1AiDefinition> definitions)
        {
            var result = new Gs1ParseResult();

            if (string.IsNullOrWhiteSpace(barcode))
            {
                result.IsValid = false;
                result.ErrorMessage = "Barcode is empty.";
                return result;
            }

            // Remove typical GS1 AIM Symbology Identifiers if at the start (GS1-128, DataMatrix, DataBar, QR)
            if (barcode.StartsWith("]C1", StringComparison.Ordinal) ||
                barcode.StartsWith("]d2", StringComparison.Ordinal) ||
                barcode.StartsWith("]e0", StringComparison.Ordinal) ||
                barcode.StartsWith("]Q3", StringComparison.Ordinal))
            {
                barcode = barcode.Substring(3);
            }

            // Pre-process raw string: if it starts with 8110 or 8112 without parenthesis, inject them so standard parser flow works
            if ((barcode.StartsWith("8110") || barcode.StartsWith("8112")) && !barcode.StartsWith("("))
            {
                barcode = $"({barcode.Substring(0, 4)}){barcode.Substring(4)}";
            }

            int index = 0;
            while (index < barcode.Length)
            {
                // Check if it starts with an FNC1 character/group separator, usually represented by ASCII 29 in clean strings
                if (barcode[index] == (char)29)
                {
                    index++;
                    continue;
                }

                // AI is typically 2 to 4 digits
                Gs1AiDefinition? matchedDef = null;
                int aiLength = 0;
                bool usedParentheses = false;

                // Check for explicit parenthesis around AI
                if (barcode[index] == '(')
                {
                    int closeParenIndex = barcode.IndexOf(')', index);
                    if (closeParenIndex > index + 1)
                    {
                        string possibleAi = barcode.Substring(index + 1, closeParenIndex - index - 1);
                        matchedDef = definitions.FirstOrDefault(d => d.Ai == possibleAi);
                        if (matchedDef != null)
                        {
                            aiLength = closeParenIndex - index + 1; // Include both parenthesis
                            usedParentheses = true;
                        }
                    }
                }

                if (matchedDef == null)
                {
                    for (int i = 4; i >= 2; i--)
                    {
                        if (index + i <= barcode.Length)
                        {
                            string possibleAi = barcode.Substring(index, i);
                            matchedDef = definitions.FirstOrDefault(d => d.Ai == possibleAi);
                            if (matchedDef != null)
                            {
                                aiLength = i;
                                break;
                            }
                        }
                    }
                }

                if (matchedDef == null)
                {
                    result.IsValid = false;
                    result.ErrorMessage = $"Unknown Application Identifier at position {index}: {barcode.Substring(index)}";
                    result.UnparsedData = barcode.Substring(index);
                    break;
                }

                index += aiLength;

                // Extract value
                string rawValue = "";
                if (matchedDef.IsVariableLength)
                {
                    // Look for Group Separator (ASCII 29), next parenthesized AI (when parsing HRI), or end of string
                    int gsIndex = barcode.IndexOf((char)29, index);
                    int nextParenIndex = usedParentheses ? barcode.IndexOf('(', index) : -1;

                    int terminatorIndex = -1;
                    bool advancePastTerminator = false;
                    if (gsIndex >= 0 && nextParenIndex >= 0)
                    {
                        if (gsIndex <= nextParenIndex)
                        {
                            terminatorIndex = gsIndex;
                            advancePastTerminator = true;
                        }
                        else
                        {
                            terminatorIndex = nextParenIndex;
                            advancePastTerminator = false;
                        }
                    }
                    else if (gsIndex >= 0)
                    {
                        terminatorIndex = gsIndex;
                        advancePastTerminator = true;
                    }
                    else if (nextParenIndex >= 0)
                    {
                        terminatorIndex = nextParenIndex;
                        advancePastTerminator = false;
                    }

                    if (terminatorIndex >= 0)
                    {
                        int length = terminatorIndex - index;
                        if (length > matchedDef.MaxLength)
                        {
                            result.IsValid = false;
                            result.ErrorMessage = $"Value for AI {matchedDef.Ai} exceeds maximum length of {matchedDef.MaxLength}.";
                            rawValue = barcode.Substring(index, Math.Min(barcode.Length - index, matchedDef.MaxLength));
                            index += rawValue.Length;
                        }
                        else
                        {
                            rawValue = barcode.Substring(index, length);
                            index = advancePastTerminator ? terminatorIndex + 1 : terminatorIndex;
                        }
                    }
                    else
                    {
                        // No terminator found, take up to MaxLength or end of string
                        int length = Math.Min(barcode.Length - index, matchedDef.MaxLength);
                        rawValue = barcode.Substring(index, length);
                        index += length;
                    }
                }
                else
                {
                    // Fixed length
                    if (index + matchedDef.MaxLength <= barcode.Length)
                    {
                        rawValue = barcode.Substring(index, matchedDef.MaxLength);
                        index += matchedDef.MaxLength;
                    }
                    else
                    {
                        result.IsValid = false;
                        result.ErrorMessage = $"Value for AI {matchedDef.Ai} is shorter than required fixed length of {matchedDef.MaxLength}.";
                        rawValue = barcode.Substring(index);
                        index = barcode.Length;
                    }
                }

                var parsedAi = new Gs1ParsedAi
                {
                    Ai = matchedDef.Ai,
                    Definition = matchedDef,
                    RawValue = rawValue,
                    IsValid = true // Base validation, can be enhanced with check digits
                };

                // Apply constraints if any
                if (rawValue.Length < matchedDef.MinLength || rawValue.Length > matchedDef.MaxLength)
                {
                    parsedAi.IsValid = false;
                    parsedAi.ErrorMessage = $"Length {rawValue.Length} out of bounds ({matchedDef.MinLength}-{matchedDef.MaxLength})";
                    result.IsValid = false;
                    result.ErrorMessage = $"Invalid length for AI {matchedDef.Ai}";
                }
                else if ((matchedDef.DataType ?? "").Contains("N") && !(matchedDef.DataType ?? "").Contains("X") && !System.Text.RegularExpressions.Regex.IsMatch(rawValue, "^[0-9]+$"))
                {
                    parsedAi.IsValid = false;
                    parsedAi.ErrorMessage = $"Value must be numeric for AI {matchedDef.Ai}";
                    result.IsValid = false;
                    result.ErrorMessage = $"Invalid characters in AI {matchedDef.Ai}";
                }
                else if (System.Text.RegularExpressions.Regex.IsMatch(rawValue, @"\s"))
                {
                    parsedAi.IsValid = false;
                    parsedAi.ErrorMessage = $"Value cannot contain whitespace for AI {matchedDef.Ai}";
                    result.IsValid = false;
                    result.ErrorMessage = $"Invalid characters in AI {matchedDef.Ai}";
                }

                // Check digit validation for fixed-prefix GTIN/SSCC/GCN/GDTI/GRAI/etc.
                string spec = matchedDef.Specification ?? "";
                if (spec.Contains("csum"))
                {
                    string csumValue = rawValue;
                    var prefixMatch = System.Text.RegularExpressions.Regex.Match(spec, @"N(\d+),csum");
                    if (prefixMatch.Success && int.TryParse(prefixMatch.Groups[1].Value, out int prefixLen) && rawValue.Length >= prefixLen)
                    {
                        csumValue = rawValue.Substring(0, prefixLen);
                    }

                    if (!ValidateCheckDigit(csumValue))
                    {
                        parsedAi.IsValid = false;
                        parsedAi.ErrorMessage = "Invalid check digit.";
                        result.IsValid = false;
                        if (string.IsNullOrEmpty(result.ErrorMessage))
                        {
                            result.ErrorMessage = $"Invalid check digit for AI {matchedDef.Ai}.";
                        }
                    }
                }

                result.ParsedAis.Add(parsedAi);

                // Sub-parse 8110 / 8112 Databar Coupon internal structure
                if ((matchedDef.Ai == "8110" || matchedDef.Ai == "8112") && !string.IsNullOrEmpty(rawValue))
                {
                    ParseDatabarCoupon(rawValue, result, definitions);
                }
            }

            if (string.IsNullOrEmpty(result.ErrorMessage))
            {
                result.IsValid = true;
            }

            return result;
        }

        public string DetectType(List<Gs1ParsedAi> parsedAis)
        {
            if (parsedAis.Any(a => a.Ai == "8110" || a.Ai == "8112")) return "GS1 Databar Coupon";
            if (parsedAis.Any(a => a.Ai == "00")) return "SSCC-18";
            if (parsedAis.Any(a => a.Ai == "01"))
            {
                if (parsedAis.Any(a => a.Ai == "10" || a.Ai == "21")) return "GS1-128 (GTIN + Attributes)";
                return "GTIN-14";
            }
            if (parsedAis.Any(a => a.Ai == "255")) return "GCN";
            if (parsedAis.Any(a => a.Ai == "253")) return "GDTI";

            return "GS1 Generic";
        }

        private void ParseDatabarCoupon(string rawValue, Gs1ParseResult result, List<Gs1AiDefinition> definitions)
        {
            int index = 0;

            string Read(int len)
            {
                if (index >= rawValue.Length) return "";
                if (index + len > rawValue.Length) len = rawValue.Length - index;
                string v = rawValue.Substring(index, len);
                index += len;
                return v;
            }

            int ReadInt(int len)
            {
                string v = Read(len);
                if (string.IsNullOrEmpty(v)) return 0;
                return int.TryParse(v, out int resultVal) ? resultVal : 0;
            }

            void AddSubAi(string title, string value)
            {
                var def = definitions.FirstOrDefault(d => d.Ai == "└─" && d.Title == title)
                          ?? new Gs1AiDefinition { Title = title, Ai = "└─" };

                result.ParsedAis.Add(new Gs1ParsedAi
                {
                    Ai = "└─",
                    RawValue = value,
                    IsValid = true,
                    Definition = def
                });
            }

            int primaryCpLen = ReadInt(1);
            AddSubAi("Primary Company Prefix Length", primaryCpLen.ToString());
            AddSubAi("Primary Company Prefix", Read(primaryCpLen + 6));

            AddSubAi("Offer Code", Read(6));

            int saveValueLen = ReadInt(1);
            AddSubAi("Save Value Length", saveValueLen.ToString());
            AddSubAi("Save Value", Read(saveValueLen));

            int primaryReqLen = ReadInt(1);
            AddSubAi("Primary Purchase Requirement Length", primaryReqLen.ToString());
            AddSubAi("Primary Purchase Requirement", Read(primaryReqLen));

            AddSubAi("Primary Purchase Requirement Code", Read(1));
            AddSubAi("Primary Purchase Family Code", Read(3));

            var parsedFields = new HashSet<string>();

            while (index < rawValue.Length)
            {
                string field = Read(1);
                if (field == "0")
                {
                    AddSubAi("Data Field 0", Read(2));
                    parsedFields.Add("0");
                }
                else if (field == "1")
                {
                    AddSubAi("2nd Additional Purchase Rules Code", Read(1));
                    int p2ReqLen = ReadInt(1);
                    AddSubAi("2nd Purchase Requirement Length", p2ReqLen.ToString());
                    AddSubAi("2nd Purchase Requirement", Read(p2ReqLen));

                    AddSubAi("2nd Purchase Requirement Code", Read(1));
                    AddSubAi("2nd Purchase Family Code", Read(3));

                    int cpVli = ReadInt(1);
                    AddSubAi("2nd Purchase Company Prefix Length", cpVli.ToString());
                    if (cpVli == 9) AddSubAi("2nd Purchase Company Prefix", "N/A");
                    else AddSubAi("2nd Purchase Company Prefix", Read(cpVli + 6));

                    parsedFields.Add("1");
                }
                else if (field == "2")
                {
                    int p3ReqLen = ReadInt(1);
                    AddSubAi("3rd Purchase Requirement Length", p3ReqLen.ToString());
                    AddSubAi("3rd Purchase Requirement", Read(p3ReqLen));

                    AddSubAi("3rd Purchase Requirement Code", Read(1));
                    AddSubAi("3rd Purchase Family Code", Read(3));

                    int cpVli = ReadInt(1);
                    AddSubAi("3rd Purchase Company Prefix Length", cpVli.ToString());
                    if (cpVli == 9) AddSubAi("3rd Purchase Company Prefix", "N/A");
                    else AddSubAi("3rd Purchase Company Prefix", Read(cpVli + 6));

                    parsedFields.Add("2");
                }
                else if (field == "3")
                {
                    AddSubAi("Expiration Date", Read(6));
                    parsedFields.Add("3");
                }
                else if (field == "4")
                {
                    AddSubAi("Start Date", Read(6));
                    parsedFields.Add("4");
                }
                else if (field == "5")
                {
                    // Serial Number VLI + 6 = Length
                    int serialVli = ReadInt(1);
                    AddSubAi("Serial Number Length", serialVli.ToString());
                    AddSubAi("Serial Number", Read(serialVli + 6));
                    parsedFields.Add("5");
                }
                else if (field == "6")
                {
                    int retailerVli = ReadInt(1);
                    AddSubAi("Retailer Company Prefix / GLN Length", retailerVli.ToString());
                    AddSubAi("Retailer Company Prefix / GLN", Read(retailerVli + 6));
                    parsedFields.Add("6");
                }
                else if (field == "9")
                {
                    AddSubAi("Save Value Code", Read(1));
                    AddSubAi("Applies to Which Item", Read(1));
                    AddSubAi("Store Coupon", Read(1));
                    AddSubAi("Don't Multiply Flag", Read(1));
                    parsedFields.Add("9");
                }
                else
                {
                    AddSubAi($"Unknown Field ({field})", Read(rawValue.Length - index));
                    break;
                }
            }

            // Always add missing optional fields so they can be manipulated
            if (!parsedFields.Contains("0"))
            {
                AddSubAi("Data Field 0", "");
            }
            if (!parsedFields.Contains("1"))
            {
                AddSubAi("2nd Additional Purchase Rules Code", "");
                AddSubAi("2nd Purchase Requirement", "");
                AddSubAi("2nd Purchase Requirement Code", "");
                AddSubAi("2nd Purchase Family Code", "");
                AddSubAi("2nd Purchase Company Prefix", "");
            }
            if (!parsedFields.Contains("2"))
            {
                AddSubAi("3rd Purchase Requirement", "");
                AddSubAi("3rd Purchase Requirement Code", "");
                AddSubAi("3rd Purchase Family Code", "");
                AddSubAi("3rd Purchase Company Prefix", "");
            }
            if (!parsedFields.Contains("3"))
            {
                AddSubAi("Expiration Date", "");
            }
            if (!parsedFields.Contains("4"))
            {
                AddSubAi("Start Date", "");
            }
            if (!parsedFields.Contains("5"))
            {
                AddSubAi("Serial Number", "");
            }
            if (!parsedFields.Contains("6"))
            {
                AddSubAi("Retailer Company Prefix / GLN", "");
            }
            if (!parsedFields.Contains("9"))
            {
                AddSubAi("Save Value Code", "");
                AddSubAi("Applies to Which Item", "");
                AddSubAi("Store Coupon", "");
                AddSubAi("Don't Multiply Flag", "");
            }
        }

        private bool ValidateCheckDigit(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2) return false;
            if (!char.IsDigit(value[value.Length - 1])) return false;

            // GS1 Check Digit Calculation (Modulo 10)
            int sum = 0;
            string payload = value.Substring(0, value.Length - 1);
            int checkDigit = value[value.Length - 1] - '0';

            bool multiplyBy3 = true;
            for (int i = payload.Length - 1; i >= 0; i--)
            {
                if (!char.IsDigit(payload[i])) return false;
                int digit = payload[i] - '0';
                sum += digit * (multiplyBy3 ? 3 : 1);
                multiplyBy3 = !multiplyBy3;
            }

            int calculatedCheckDigit = (10 - (sum % 10)) % 10;
            return checkDigit == calculatedCheckDigit;
        }
    }
}
