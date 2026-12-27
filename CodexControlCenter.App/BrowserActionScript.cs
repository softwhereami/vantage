using System.Text.Json;

namespace CodexControlCenter.App;

// The only supported actions are fixed scripts. Page text and selectors are untrusted.
internal static class BrowserActionScript
{
    private const string Find = """
        const find = (selector) => {
          if (!selector || selector.length > 400) return null;
          let nodes; try { nodes=document.querySelectorAll(selector); } catch { return null; }
          if (nodes.length !== 1) return null;
          const e=nodes[0], r=e.getBoundingClientRect(), style=getComputedStyle(e);
          if (!(e instanceof HTMLElement) || e.closest('input,textarea,select,[contenteditable],form') ||
              style.display === 'none' || style.visibility !== 'visible' || r.width <= 0 || r.height <= 0) return null;
          return e;
        };
        const describe = e => JSON.stringify({
          tag:e.localName, id:(e.id||'').slice(0,100), role:(e.getAttribute('role')||'').slice(0,80),
          text:(e.innerText||'').replace(/\\s+/g,' ').trim().slice(0,160),
          href:e instanceof HTMLAnchorElement ? e.href : '',
          x:Math.round(e.getBoundingClientRect().x), y:Math.round(e.getBoundingClientRect().y),
          width:Math.round(e.getBoundingClientRect().width), height:Math.round(e.getBoundingClientRect().height)
        });
        """;

    internal static string Inspect(string selector) => $$"""
        (()=>{ {{Find}}
          const e=find({{JsonSerializer.Serialize(selector)}});
          return e ? describe(e) : null;
        })()
        """;

    internal static string Apply(string selector,string description,string action)
    {
        if (action is not ("scroll" or "click")) throw new ArgumentException("Unsupported action.",nameof(action));
        return $$"""
            (()=>{ {{Find}}
              const e=find({{JsonSerializer.Serialize(selector)}});
              if (!e || describe(e)!=={{JsonSerializer.Serialize(description)}}) return 'changed';
              if ({{JsonSerializer.Serialize(action)}}==='scroll') e.scrollIntoView({block:'center'});
              else e.click();
              return 'ok';
            })()
            """;
    }
}
