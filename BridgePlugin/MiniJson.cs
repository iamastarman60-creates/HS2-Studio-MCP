using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HS2_Studio_MCP
{
    /// <summary>
    /// Zero-dependency UTF-8 JSON parser and serializer safe for Japanese strings and Unity float values.
    /// </summary>
    public static class MiniJson
    {
        public static object Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            return Parser.Parse(json);
        }

        public static string Serialize(object obj)
        {
            return Serializer.Serialize(obj);
        }

        private sealed class Parser : IDisposable
        {
            private const string WordBreak = "{}[],:\"";
            private StringReader _json;

            private Parser(string jsonString)
            {
                _json = new StringReader(jsonString);
            }

            public static object Parse(string jsonString)
            {
                using (var instance = new Parser(jsonString))
                {
                    var result=instance.ParseValue();
                    instance.EatWhitespace();
                    if (instance._json.Peek()!=-1) throw new InvalidDataException("Trailing JSON");
                    return result;
                }
            }

            public void Dispose()
            {
                if (_json != null)
                {
                    _json.Dispose();
                    _json = null;
                }
            }

            private enum TOKEN
            {
                NONE,
                CURLY_OPEN,
                CURLY_CLOSE,
                SQUARED_OPEN,
                SQUARED_CLOSE,
                COLON,
                COMMA,
                STRING,
                NUMBER,
                TRUE,
                FALSE,
                NULL
            }

            private Dictionary<string, object> ParseObject()
            {
                var table = new Dictionary<string, object>(StringComparer.Ordinal);
                _json.Read();
                TOKEN token=NextToken;
                if (token==TOKEN.CURLY_CLOSE) return table;
                while (true)
                {
                    if (token!=TOKEN.STRING) throw new InvalidDataException("JSON key");
                    string name=ParseString();
                    if (NextToken!=TOKEN.COLON) throw new InvalidDataException("JSON colon");
                    _json.Read();
                    table.Add(name,ParseValue());
                    token=NextToken;
                    if (token==TOKEN.CURLY_CLOSE) return table;
                    if (token!=TOKEN.COMMA) throw new InvalidDataException("JSON separator");
                    token=NextToken;
                }
            }

            private List<object> ParseArray()
            {
                var array=new List<object>();
                _json.Read();
                TOKEN token=NextToken;
                if (token==TOKEN.SQUARED_CLOSE) return array;
                while (true)
                {
                    array.Add(ParseByToken(token));
                    token=NextToken;
                    if (token==TOKEN.SQUARED_CLOSE) return array;
                    if (token!=TOKEN.COMMA) throw new InvalidDataException("JSON separator");
                    token=NextToken;
                }
            }

            private object ParseValue()
            {
                return ParseByToken(NextToken);
            }

            private object ParseByToken(TOKEN token)
            {
                switch (token)
                {
                    case TOKEN.STRING: return ParseString();
                    case TOKEN.NUMBER: return ParseNumber();
                    case TOKEN.CURLY_OPEN: return ParseObject();
                    case TOKEN.SQUARED_OPEN: return ParseArray();
                    case TOKEN.TRUE: return true;
                    case TOKEN.FALSE: return false;
                    case TOKEN.NULL: return null;
                    default: throw new InvalidDataException("JSON value");
                }
            }

            private string ParseString()
            {
                var s = new StringBuilder();
                _json.Read(); // '"'
                bool parsing = true;
                while (parsing)
                {
                    if (_json.Peek() == -1) throw new InvalidDataException("Unterminated string");
                    char c = NextChar;
                    if(c<32) throw new InvalidDataException("JSON control character");
                    switch (c)
                    {
                        case '"':
                            parsing = false;
                            break;
                        case '\\':
                            if (_json.Peek() == -1)
                            {
                                throw new InvalidDataException("Unterminated escape");
                            }
                            c = NextChar;
                            switch (c)
                            {
                                case '"':
                                case '\\':
                                case '/':
                                    s.Append(c);
                                    break;
                                case 'b': s.Append('\b'); break;
                                case 'f': s.Append('\f'); break;
                                case 'n': s.Append('\n'); break;
                                case 'r': s.Append('\r'); break;
                                case 't': s.Append('\t'); break;
                                case 'u':
                                    var hex = new char[4];
                                    for (int i = 0; i < 4; i++) hex[i] = NextChar;
                                    s.Append((char)Convert.ToInt32(new string(hex), 16));
                                    break;
                                default: throw new InvalidDataException("JSON escape");
                            }
                            break;
                        default:
                            s.Append(c);
                            break;
                    }
                }
                return s.ToString();
            }

            private object ParseNumber()
            {
                string number = NextWord;
                if (!System.Text.RegularExpressions.Regex.IsMatch(number,@"^-?(0|[1-9][0-9]*)([.][0-9]+)?([eE][+-]?[0-9]+)?$"))
                    throw new InvalidDataException("JSON number");
                if (number.IndexOf('.') == -1 && number.IndexOf('e') == -1 && number.IndexOf('E') == -1)
                {
                    long parsedInt;
                    if (long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
                        return parsedInt;
                }
                double parsedDouble;
                if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedDouble) || double.IsInfinity(parsedDouble) || double.IsNaN(parsedDouble)) throw new InvalidDataException("Invalid JSON number");
                return parsedDouble;
            }

            private void EatWhitespace()
            {
                while (_json.Peek() != -1 && char.IsWhiteSpace(PeekChar))
                    _json.Read();
            }

            private char PeekChar
            {
                get { return Convert.ToChar(_json.Peek()); }
            }

            private char NextChar
            {
                get { return Convert.ToChar(_json.Read()); }
            }

            private string NextWord
            {
                get
                {
                    var word = new StringBuilder();
                    while (_json.Peek() != -1 && !IsWordBreak(PeekChar))
                        word.Append(NextChar);
                    return word.ToString();
                }
            }

            private static bool IsWordBreak(char c)
            {
                return char.IsWhiteSpace(c) || WordBreak.IndexOf(c) != -1;
            }

            private TOKEN NextToken
            {
                get
                {
                    EatWhitespace();
                    if (_json.Peek() == -1) return TOKEN.NONE;
                    switch (PeekChar)
                    {
                        case '{': return TOKEN.CURLY_OPEN;
                        case '}': _json.Read(); return TOKEN.CURLY_CLOSE;
                        case '[': return TOKEN.SQUARED_OPEN;
                        case ']': _json.Read(); return TOKEN.SQUARED_CLOSE;
                        case ',': _json.Read(); return TOKEN.COMMA;
                        case '"': return TOKEN.STRING;
                        case ':': return TOKEN.COLON;
                        case '0':
                        case '1':
                        case '2':
                        case '3':
                        case '4':
                        case '5':
                        case '6':
                        case '7':
                        case '8':
                        case '9':
                        case '-':
                            return TOKEN.NUMBER;
                    }
                    switch (NextWord)
                    {
                        case "false": return TOKEN.FALSE;
                        case "true": return TOKEN.TRUE;
                        case "null": return TOKEN.NULL;
                    }
                    return TOKEN.NONE;
                }
            }
        }

        private sealed class Serializer
        {
            private readonly StringBuilder _builder = new StringBuilder();

            public static string Serialize(object obj)
            {
                var instance = new Serializer();
                instance.SerializeValue(obj);
                return instance._builder.ToString();
            }

            private void SerializeValue(object value)
            {
                if (value == null)
                {
                    _builder.Append("null");
                    return;
                }
                string asStr = value as string;
                if (asStr != null)
                {
                    SerializeString(asStr);
                    return;
                }
                if (value is bool)
                {
                    _builder.Append((bool)value ? "true" : "false");
                    return;
                }
                IDictionary asDict = value as IDictionary;
                if (asDict != null)
                {
                    SerializeObject(asDict);
                    return;
                }
                IList asList = value as IList;
                if (asList != null)
                {
                    SerializeArray(asList);
                    return;
                }
                if (value is char)
                {
                    SerializeString(value.ToString());
                    return;
                }
                SerializeOther(value);
            }

            private void SerializeObject(IDictionary obj)
            {
                bool first = true;
                _builder.Append('{');
                foreach (object e in obj.Keys)
                {
                    if (!first) _builder.Append(',');
                    SerializeString(e.ToString());
                    _builder.Append(':');
                    SerializeValue(obj[e]);
                    first = false;
                }
                _builder.Append('}');
            }

            private void SerializeArray(IList anArray)
            {
                _builder.Append('[');
                bool first = true;
                for (int i = 0; i < anArray.Count; i++)
                {
                    if (!first) _builder.Append(',');
                    SerializeValue(anArray[i]);
                    first = false;
                }
                _builder.Append(']');
            }

            private void SerializeString(string str)
            {
                _builder.Append('\"');
                for (int i = 0; i < str.Length; i++)
                {
                    char c = str[i];
                    switch (c)
                    {
                        case '"': _builder.Append("\\\""); break;
                        case '\\': _builder.Append("\\\\"); break;
                        case '\b': _builder.Append("\\b"); break;
                        case '\f': _builder.Append("\\f"); break;
                        case '\n': _builder.Append("\\n"); break;
                        case '\r': _builder.Append("\\r"); break;
                        case '\t': _builder.Append("\\t"); break;
                        default:
                            int codepoint = Convert.ToInt32(c);
                            if (codepoint < 32)
                                _builder.Append("\\u" + codepoint.ToString("x4"));
                            else
                                _builder.Append(c);
                            break;
                    }
                }
                _builder.Append('\"');
            }

            private void SerializeOther(object value)
            {
                if (value is float)
                {
                    float f = (float)value;
                    if (float.IsNaN(f) || float.IsInfinity(f)) throw new InvalidDataException("Invalid JSON float");
                    else _builder.Append(f.ToString("R", CultureInfo.InvariantCulture));
                }
                else if (value is double)
                {
                    double d = (double)value;
                    if (double.IsNaN(d) || double.IsInfinity(d)) throw new InvalidDataException("Invalid JSON double");
                    else _builder.Append(d.ToString("R", CultureInfo.InvariantCulture));
                }
                else if (value is int || value is uint || value is long || value is ulong || value is sbyte || value is byte || value is short || value is ushort)
                {
                    _builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                }
                else if (value is decimal)
                {
                    _builder.Append(((decimal)value).ToString(CultureInfo.InvariantCulture));
                }
                else if (value is Enum)
                {
                    SerializeString(value.ToString());
                }
                else
                {
                    SerializeString(value.ToString());
                }
            }
        }
    }
}
