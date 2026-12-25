import {mountBranchActivity} from '../../js/branch-activity-renderer.mjs';

export function attach(root, dotnet, storageKey, workspaceName) {
    const get = name => root.querySelector('[data-ba="' + name + '"]');
    const canvas = root.querySelector('canvas');
    const events = new AbortController();
    let graph = null, version = 0, pending = null, visible = true, disposed = false, state = null;
    let dependencies = false, explicitReview = false, query = '';
    const bind = (name, type, fn) => get(name).addEventListener(type, fn, {signal: events.signal});
    const disable = (name, value) => { get(name).disabled = value; };
    function save() {
        if (!graph || disposed) return;
        try {
            const value = JSON.stringify(graph.snapshot());
            if (value.length < 600000) localStorage.setItem(storageKey, value);
        } catch { /* local UI state is optional */ }
    }
    function render(s) {
        state = s;
        const moment = s.moment, repo = s.coverage.find(r => r.id === moment?.repoId);
        get('subject').textContent = moment?.subject || (moment ? '(Empty commit message)' : 'Workspace foundation');
        get('meta').textContent = moment ? repo.name + ' · ' + moment.sha.slice(0, 8) + ' · ' + (moment.author || 'Unknown author') : 'Branch base';
        get('detail').textContent = moment ? moment.changes.length + ' changed paths' + (moment.time ? ' · ' + new Date(moment.time).toLocaleString() : '') : 'Committed activity appears here as the branch develops.';
        get('cursor').max = s.total; get('cursor').value = s.cursor;
        get('count').textContent = s.cursor + ' / ' + s.total;
        get('play').textContent = s.playing ? 'Pause' : 'Play';
        get('follow').setAttribute('aria-pressed', String(s.follow));
        get('speed').value = String(s.speed);
        const incomplete = s.coverage.filter(r => r.coverage !== 'complete');
        get('coverage').textContent = pending ? 'History updated - Go live to adopt' : incomplete.length ? incomplete.length + ' of ' + s.coverage.length + ' repositories incomplete' : s.coverage.length + ' repositories · committed changes';
        get('coverage').title = incomplete.map(r => r.name + ': ' + (r.error || r.coverage)).join('\n');
        for (const name of ['play','replay','cursor']) disable(name, !s.total);
        disable('prev', !s.cursor); disable('next', s.cursor >= s.total);
        disable('review', !moment); disable('cumulative', !s.cursor);
        disable('live', !pending && !explicitReview && s.cursor === s.total && !s.playing);
        get('search-tools').hidden = !query;
        get('matches').textContent = s.matchCount ? (s.matchIndex + 1) + ' / ' + s.matchCount : 'No visible matches';
        disable('match-prev', !s.matchCount); disable('match-next', !s.matchCount);
        save();
    }
    function reviewIntent(value){explicitReview=value;graph?.setLive(!value);}
    function openReview(cumulative, repo, path) {
        if (!graph || !state) return;
        reviewIntent(true); graph.pause();
        const moment = graph.state().moment;
        dotnet.invokeMethodAsync('OpenReview', version, repo ?? moment?.repoId ?? null, moment?.sha ?? null, graph.state().vector, cumulative, path ?? null)
            .catch(error => console.warn('Historical review unavailable', error));
    }
    function setHistory(nextVersion, payload, edges) {
        if (disposed) return false;
        if (!graph) {
            version = nextVersion;
            graph = mountBranchActivity(canvas, payload, {workspaceName, dependencies: edges, onState: render,
                onFile: (repo, path) => openReview(true, repo, path), onSearchNavigate:()=>reviewIntent(true)});
            let saved = null;
            try { saved = JSON.parse(localStorage.getItem(storageKey) || 'null'); } catch { }
            graph.setPending(Object.fromEntries(payload.map(r => [r.id, r.pending || 0])));
            if (!saved || !graph.restore(saved)) graph.play();
            if (!visible) graph.suspend(true);
            render(graph.state());
            return true;
        }
        // Do not replace a pinned historical moment if its exact revision vector cannot be recovered.
        // A live user can explicitly adopt rewritten history with the Go live action.
        const before = graph.state();
        const wasEnd = before.cursor === before.total;
        const live = wasEnd && !explicitReview;
        const result = graph.replace(payload, {live, allowReset:live && before.total === 0});
        if (result.pending) {
            pending = {nextVersion,payload,edges};
            render(graph.state());
            return false;
        }
        version = nextVersion; pending = null; graph.setDependencies(edges);
        graph.setPending(Object.fromEntries(payload.map(r => [r.id, r.pending || 0])));
        if (live && before.total === 0 && graph.state().total > 0) { graph.seek(0); graph.play(); }
        render(graph.state()); return true;
    }
    function goLive() {
        reviewIntent(false);
        if (pending) {
            const p = pending; pending = null;
            graph.replace(p.payload, {allowReset:true, live:true});
            version = p.nextVersion; graph.setDependencies(p.edges);
            graph.setPending(Object.fromEntries(p.payload.map(r=>[r.id,r.pending||0])));
            dotnet.invokeMethodAsync('AdoptHistory', version).catch(()=>{});
        }
        graph.seek(graph.state().total);
        graph.fit();
        render(graph.state());
    }
    bind('play','click',()=>{if(!graph)return;if(graph.state().playing){reviewIntent(true);graph.pause();}else{reviewIntent(false);graph.play();}});
    bind('prev','click',()=>{if(graph){reviewIntent(true);graph.seek(graph.state().cursor-1);}});
    bind('next','click',()=>{if(graph){reviewIntent(true);graph.seek(graph.state().cursor+1);}});
    bind('replay','click',()=>{if(graph){reviewIntent(false);graph.seek(0);graph.play();}});
    bind('cursor','input',()=>{if(graph){reviewIntent(true);graph.seek(Number(get('cursor').value));}});
    bind('speed','change',()=>graph?.setSpeed(Number(get('speed').value)));
    bind('follow','click',()=>graph?.setFollow(!graph.state().follow));
    bind('zoom-in','click',()=>graph?.zoomIn());
    bind('zoom-out','click',()=>graph?.zoomOut());
    bind('fit','click',()=>graph?.fit());
    bind('reset','click',()=>graph?.resetLayout());
    bind('dependencies','click',()=>{dependencies=!dependencies;get('dependencies').setAttribute('aria-pressed',String(dependencies));graph?.showDependencies(dependencies);});
    bind('review','click',()=>openReview(false));
    bind('cumulative','click',()=>openReview(true));
    bind('live','click',()=>{if(graph)goLive();});
    bind('match-prev','click',()=>graph?.nextMatch(-1));
    bind('match-next','click',()=>graph?.nextMatch(1));
    function search(value) {query=String(value??'').trim();graph?.search(query);}
    function setVisible(value) {visible=value;graph?.suspend(!value);if(value&&graph)render(graph.state());}
    function dispose() {if(disposed)return;save();disposed=true;events.abort();graph?.dispose();graph=null;}
    return {setHistory,search,setVisible,dispose,nextMatch:direction=>graph?.nextMatch(direction),setPending:counts=>graph?.setPending(counts)};
}
