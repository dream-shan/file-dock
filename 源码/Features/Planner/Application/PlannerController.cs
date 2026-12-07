using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace FileDockDemo.Features.Planner;

internal sealed class PlannerUndo
{
    internal readonly string Target;
    internal readonly IReadOnlyList<PlanItem> Before;
    internal readonly HashSet<string> Children;
    internal PlannerUndo(string target,IReadOnlyList<PlanItem> before,IEnumerable<string> children){Target=target;Before=before;Children=new(children);}
}

// Application operations: no Window, controls, AppState or file-system access.
internal sealed class PlannerController : IDisposable
{
    private bool _disposed;
    private readonly IPlannerStore _store;
    private readonly SemaphoreSlim _operations=new(1);
    internal Task Pending {get;private set;}=Task.CompletedTask;
    internal PlannerController(IPlannerStore store)=>_store=store;
    private List<PlanItem> Copy()=>_store.Read().Select(p=>p.Copy()).ToList();
    internal IReadOnlyList<PlanItem> Items(bool managing,DateTime today)=>_store.Read()
        .Where(p=>managing || PlanRules.Appears(p,today))
        .OrderBy(p=>PlanRules.DoneToday(p,today)).ThenBy(p=>p.CreatedAt).ToArray();
    internal IReadOnlyList<CountdownItem> ReadCountdowns()=>_store.ReadCountdowns();
    internal IReadOnlyList<CountdownItem> Countdowns(bool includeAll,DateTime today)=>_store.ReadCountdowns()
        .Where(p=>includeAll||p.Annual||p.Days(today)>=0)
        .OrderBy(p=>p.Days(today)<0).ThenBy(p=>p.Next(today)).ToArray();
    internal Task<bool> SaveCountdownAsync(string? replaceId,CountdownItem? value)=>Execute(()=>{
        var list=_store.ReadCountdowns().Where(p=>p.Id!=replaceId).Select(p=>p.Copy()).ToList();
        if(value!=null)list.Add(value.Copy());
        return _store.WriteCountdownsAsync(list);
    });
    internal PlanItem CreateDraft(PlanItem? item)
    {
        var draft=item?.Copy()??new PlanItem{ScheduleSchema=1,Level=3,ScheduledDate=PlanRules.Today};
        if(draft.Migrated && draft.ScheduledDate<PlanRules.Today)draft.ScheduledDate=PlanRules.Today;
        return draft;
    }
    private Task<T> Execute<T>(Func<Task<T>> operation)
    {
        var task=RunAsync(operation);Pending=Pending.IsCompleted?task:Task.WhenAll(Pending,task);return task;
    }
    private async Task<T> RunAsync<T>(Func<Task<T>> operation)
    {
        try { await _operations.WaitAsync(); }
        catch (ObjectDisposedException) { return default!; }
        try{return await operation();}
        finally{try{_operations.Release();}catch(ObjectDisposedException){}}
    }
    public void Dispose()
    {
        if(_disposed)return;
        _disposed=true;
        try{_operations.Dispose();}catch(ObjectDisposedException){}
    }
    internal Task<bool> SaveAsync(PlanItem plan)
    {
        var draft=plan.Copy();
        return Execute(()=>{
            var items=Copy();int index=items.FindIndex(p=>p.Id==draft.Id);
            // 一次性计划改期后，旧的完成状态针对的是原日期，需要重置以免新日期直接显示为已完成。
            if(index>=0 && draft.Kind=="once" && items[index].ScheduledDate.Date!=draft.ScheduledDate.Date)
                PlanRules.SetDone(draft,false);
            if(index<0)items.Add(draft);else items[index]=draft;return _store.TryWriteAsync(items,draft.Level);});
    }
    internal Task<bool> ReconcileAsync(DateTime today)=>Execute(()=>{
        var items=Copy();return PlanRules.Reconcile(items,today)?_store.TryWriteAsync(items):Task.FromResult(true);
    });
    internal Task<bool> SetDoneAsync(string id,bool done,DateTime? day=null)=>Execute(()=>{
        var items=Copy();var p=items.FirstOrDefault(p=>p.Id==id);if(p==null)return Task.FromResult(false);
        PlanRules.SetDone(p,done,day);return _store.TryWriteAsync(items);
    });
    internal Task<(bool Success,PlannerUndo? Undo)> DeleteAsync(string id)=>Execute<(bool,PlannerUndo?)>(async ()=>
    {
        var before=Copy();if(!before.Any(p=>p.Id==id))return (false,null);
        var children=before.Where(p=>p.ParentId==id).Select(p=>p.Id).ToArray();
        var items=before.Where(p=>p.Id!=id).Select(p=>p.Copy()).ToList();
        foreach(var child in items.Where(p=>p.ParentId==id))child.ParentId=null;
        return await _store.TryWriteAsync(items)?(true,new PlannerUndo(id,before,children)):(false,null);
    });
    internal Task<bool> UndoAsync(PlannerUndo undo)=>Execute(()=>
    {
        var items=Copy();
        // 只恢复被删除的目标项：期间由清理规则移除的无关计划不应因撤销而复活。
        if(!items.Any(p=>p.Id==undo.Target))
        {
            var target=undo.Before.FirstOrDefault(p=>p.Id==undo.Target);
            if(target!=null)items.Add(target.Copy());
        }
        foreach(var id in undo.Children)
        {
            var now=items.FirstOrDefault(p=>p.Id==id);
            var old=undo.Before.FirstOrDefault(p=>p.Id==id);
            if(now!=null&&old!=null)now.ParentId=old.ParentId;
        }
        return _store.TryWriteAsync(items);
    });
}
