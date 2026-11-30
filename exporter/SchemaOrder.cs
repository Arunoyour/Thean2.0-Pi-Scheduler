using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

internal static class SchemaOrder
{
    private sealed class References(Action<string?,string> reference) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(SchemaObjectName node) { if(node.BaseIdentifier!=null)reference(node.SchemaIdentifier?.Value,node.BaseIdentifier.Value);base.ExplicitVisit(node); }
        public override void ExplicitVisit(FunctionCall node)
        {
            if(node.CallTarget is MultiPartIdentifierCallTarget target && target.MultiPartIdentifier.Identifiers.Count>0)
                reference(target.MultiPartIdentifier.Identifiers.Last().Value,node.FunctionName.Value);
            else if(node.CallTarget==null)reference(null,node.FunctionName.Value);
            base.ExplicitVisit(node);
        }
    }
    private const string Defaults = "SET NOCOUNT ON; SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET NUMERIC_ROUNDABORT OFF;";
    private const string Identifier = @"(?:\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)";
    private static int StatementStart(string text)
    {
        var i=0;
        while(i<text.Length)
        {
            if(char.IsWhiteSpace(text[i])) { i++;continue; }
            if(i+1<text.Length && text[i]=='-' && text[i+1]=='-') { while(i<text.Length && text[i]!='\n')i++;continue; }
            if(i+1<text.Length && text[i]=='/' && text[i+1]=='*')
            {
                i+=2;var depth=1;
                while(i<text.Length && depth>0)
                {
                    if(i+1<text.Length && text[i]=='/' && text[i+1]=='*') {depth++;i+=2;}
                    else if(i+1<text.Length && text[i]=='*' && text[i+1]=='/') {depth--;i+=2;}
                    else i++;
                }
                if(depth!=0)throw new Exception("Unterminated schema comment");
                continue;
            }
            break;
        }
        return i;
    }
    private static string? Target(string batch)
    {
        var match = Regex.Match(batch, @"^\s*(?:CREATE\s+(?:OR\s+ALTER\s+)?(?:PROC(?:EDURE)?|FUNCTION|VIEW|TABLE|TYPE|SEQUENCE|SYNONYM)|ALTER\s+TABLE)\s+(" + Identifier + @"\s*\.\s*" + Identifier + ")", RegexOptions.IgnoreCase);
        if (!match.Success) match = Regex.Match(batch, @"^\s*CREATE\s+(?:UNIQUE\s+)?(?:CLUSTERED\s+|NONCLUSTERED\s+)?INDEX\s+" + Identifier + @"\s+ON\s+(" + Identifier + @"\s*\.\s*" + Identifier + ")", RegexOptions.IgnoreCase);
        return match.Success ? Regex.Replace(match.Groups[1].Value, @"[\[\]\s]", "") : null;
    }
    public static bool IsSchemaDeclaration(string text) => Regex.IsMatch(text[StatementStart(text)..],@"^CREATE\s+SCHEMA\b",RegexOptions.IgnoreCase);
    public static IEnumerable<string> Order(IEnumerable<string> input, Dictionary<string,string> inventory, Dictionary<string,List<string>> dependencies)
    {
        var groups = new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        var names = inventory.Where(kv => kv.Key.StartsWith("object:") && new[]{"P","FN","IF","TF","V"}.Contains(kv.Value.Trim())).Select(kv => kv.Key[7..]).GroupBy(n => n[(n.IndexOf('.')+1)..],StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,g => g.ToArray(),StringComparer.OrdinalIgnoreCase);
        var flags = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase){["ANSI_NULLS"]="ON",["QUOTED_IDENTIFIER"]="ON",["ANSI_PADDING"]="ON",["ANSI_WARNINGS"]="ON",["ARITHABORT"]="ON",["CONCAT_NULL_YIELDS_NULL"]="ON",["NUMERIC_ROUNDABORT"]="OFF"};
        foreach (var raw in input)
        {
            var offset=StatementStart(raw);
            if(offset==raw.Length)continue;
            var comments=raw[..offset];var batch = raw[offset..];
            if (Regex.IsMatch(batch,@"^\s*SET\s",RegexOptions.IgnoreCase))
            {
                foreach(Match flag in Regex.Matches(batch,@"\bSET\s+(ANSI_NULLS|QUOTED_IDENTIFIER|ANSI_PADDING|ANSI_WARNINGS|ARITHABORT|CONCAT_NULL_YIELDS_NULL|NUMERIC_ROUNDABORT)\s+(ON|OFF)\b",RegexOptions.IgnoreCase))flags[flag.Groups[1].Value]=flag.Groups[2].Value.ToUpperInvariant();
                continue;
            }
            var declaration = Regex.Match(batch,@"^(\s*CREATE\s+(?:OR\s+ALTER\s+)?(?:PROC(?:EDURE)?|FUNCTION|VIEW)\s+)("+Identifier+")",RegexOptions.IgnoreCase);
            if (declaration.Success && !batch[declaration.Length..].TrimStart().StartsWith('.'))
            {
                var shortName = declaration.Groups[2].Value.Trim('[',']');
                if (!names.TryGetValue(shortName,out var qualified) || qualified.Length!=1) throw new Exception("Ambiguous unqualified module: "+shortName);
                batch = declaration.Groups[1].Value + "["+qualified[0].Replace(".","].[")+"]"+batch[declaration.Length..];
            }
            var target=Target(batch) ?? throw new Exception("Unrecognized schema statement; refusing unordered export");
            if(!groups.TryGetValue(target,out var items)) groups[target]=items=new();
            items.Add("SET NOCOUNT ON; "+string.Join(" ",flags.Select(kv=>"SET "+kv.Key+" "+kv.Value+";")));items.Add(comments+batch);
        }
        // Dependency catalog rows may be hidden from an application SQL login.
        // Derive hard creation dependencies from the actual SQL syntax as well.
        foreach(var (name,items) in groups)
        {
            if(!inventory.TryGetValue("object:"+name,out var kind) || !new[]{"U","FN","IF","TF","V","TT"}.Contains(kind.Trim()))continue;
            if(!dependencies.TryGetValue(name,out var required))dependencies[name]=required=new();
            var owner=name[..name.IndexOf('.')];
            var visitor=new References((schema,shortName)=>
            {
                var qualified=(schema??owner)+"."+shortName;
                if(!groups.ContainsKey(qualified) && schema==null)qualified="dbo."+shortName;
                if(groups.ContainsKey(qualified) && !qualified.Equals(name,StringComparison.OrdinalIgnoreCase) && !required.Contains(qualified,StringComparer.OrdinalIgnoreCase))required.Add(qualified);
            });
            foreach(var statement in items)
            {
                var start=StatementStart(statement);
                if(Regex.IsMatch(statement[start..],@"^SET\s",RegexOptions.IgnoreCase))continue;
                var parsed=new TSql160Parser(true).Parse(new StringReader(statement),out var errors);
                if(errors.Count>0)throw new Exception("Cannot parse schema dependencies for "+name+"; backup not published");
                parsed.Accept(visitor);
            }
        }
        var done=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(done.Count<groups.Count)
        {
            var progressed=false;
            foreach(var (name,items) in groups)
            {
                if(done.Contains(name))continue;
                if(dependencies.TryGetValue(name,out var required) && required.Any(d=>groups.ContainsKey(d)&&!done.Contains(d)))continue;
                foreach(var item in items)yield return item;
                done.Add(name);progressed=true;
            }
            if(!progressed)throw new Exception("Unresolved schema dependency cycle; backup not published");
        }
    }
}
