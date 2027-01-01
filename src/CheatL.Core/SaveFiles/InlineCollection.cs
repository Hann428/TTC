namespace CheatL.Core.SaveFiles;

// Delimiters in strings or nested groups do not split the surrounding list.
// Indices refer to the unmodified source, including leading and trailing spaces.
internal static class InlineCollection
{
    internal static List<(int Start,int Length)> Parts(string text, bool yaml)
    {
        static InvalidDataException Bad() => new("列表或分组不完整，已停止修改。");
        if (text.Length is <2 or >131072) throw Bad();
        var result=new List<(int,int)>();
        Span<char> stack=stackalloc char[32];
        int depth=0, start=1;
        char quote='\0';
        for (int i=0;i<text.Length;i++)
        {
            char c=text[i];
            if (quote!=0)
            {
                if (c=='\\' && (!yaml || quote=='"')) { i++; continue; }
                if (c==quote)
                {
                    if (yaml && c=='\'' && i+1<text.Length && text[i+1]=='\'') { i++; continue; }
                    quote='\0';
                }
                continue;
            }
            if (c is '"' or '\'') { quote=c; continue; }
            if (c is '[' or '{' || (!yaml && c=='('))
            {
                if (depth>=stack.Length) throw Bad();
                stack[depth++]=c=='['?']':c=='{'?'}':')';
                continue;
            }
            if (c is ']' or '}' || (!yaml && c==')'))
            {
                if (depth==0 || stack[--depth]!=c || depth==0 && i!=text.Length-1) throw Bad();
                if (depth!=0) continue;
            }
            else if (c!=',' || depth!=1) continue;
            if (result.Count>=SaveTree.MaximumNodes) throw Bad();
            var span=text.AsSpan(start,i-start);
            var part=span.Trim();
            if (part.IsEmpty)
            {
                if (depth!=0 || result.Count>0) throw Bad();
            }
            else result.Add((start+span.Length-span.TrimStart().Length,part.Length));
            start=i+1;
        }
        if (depth!=0 || quote!=0 || start!=text.Length) throw Bad();
        return result;
    }
}
