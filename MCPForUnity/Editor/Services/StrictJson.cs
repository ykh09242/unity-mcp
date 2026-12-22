namespace MCPForUnity.Editor.Services
{
    // Json.NET accepts JavaScript extensions. Check the original spelling
    // when it must be valid JSON without reformatting or coercion.
    internal static class StrictJson
    {
        internal static bool IsSingleValue(string json)
        {
            int position = 0;
            bool Digit() => position < json.Length && json[position] >= '0' && json[position] <= '9';
            void Whitespace()
            {
                while (position < json.Length && (json[position] == ' ' || json[position] == '\t' || json[position] == '\r' || json[position] == '\n'))
                    position++;
            }
            bool Take(char c)
            {
                if (position == json.Length || json[position] != c)
                    return false;
                position++;
                return true;
            }
            bool Text()
            {
                if (!Take('"'))
                    return false;
                while (position < json.Length)
                {
                    char c = json[position++];
                    if (c == '"')
                        return true;
                    if (c < 0x20)
                        return false;
                    if (c != '\\')
                        continue;
                    if (position == json.Length)
                        return false;
                    c = json[position++];
                    if (c == 'u')
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            if (position == json.Length)
                                return false;
                            char hex = json[position++];
                            if (!(hex >= '0' && hex <= '9') && !(hex >= 'a' && hex <= 'f') && !(hex >= 'A' && hex <= 'F'))
                                return false;
                        }
                    }
                    else if (c != '"' && c != '\\' && c != '/' && c != 'b' && c != 'f' && c != 'n' && c != 'r' && c != 't')
                        return false;
                }
                return false;
            }
            bool Number()
            {
                Take('-');
                if (!Take('0'))
                {
                    if (!Digit() || json[position] == '0')
                        return false;
                    while (Digit())
                        position++;
                }
                if (Take('.'))
                {
                    if (!Digit())
                        return false;
                    while (Digit())
                        position++;
                }
                if (Take('e') || Take('E'))
                {
                    if (!Take('+'))
                        Take('-');
                    if (!Digit())
                        return false;
                    while (Digit())
                        position++;
                }
                return true;
            }
            bool Value(int depth)
            {
                if (depth > 64)
                    return false;
                Whitespace();
                if (Take('{'))
                {
                    Whitespace();
                    if (Take('}'))
                        return true;
                    do
                    {
                        Whitespace();
                        if (!Text())
                            return false;
                        Whitespace();
                        if (!Take(':') || !Value(depth + 1))
                            return false;
                        Whitespace();
                        if (Take('}'))
                            return true;
                    } while (Take(','));
                    return false;
                }
                if (Take('['))
                {
                    Whitespace();
                    if (Take(']'))
                        return true;
                    do
                    {
                        if (!Value(depth + 1))
                            return false;
                        Whitespace();
                        if (Take(']'))
                            return true;
                    } while (Take(','));
                    return false;
                }
                if (position < json.Length && json[position] == '"')
                    return Text();
                return Literal("true") || Literal("false") || Literal("null") || Number();
            }
            bool Literal(string literal)
            {
                if (json.Length - position < literal.Length || string.CompareOrdinal(json, position, literal, 0, literal.Length) != 0)
                    return false;
                position += literal.Length;
                return true;
            }
            bool valid = Value(0);
            Whitespace();
            return valid && position == json.Length;
        }
    }
}
