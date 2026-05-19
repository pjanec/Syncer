const REFRESH_MS = 5000;

function badge(text) {
    const cls = (text || '').toLowerCase();
    return `<span class="badge badge-${cls}">${text}</span>`;
}

async function loadFleet(configData, membershipData) {
    try {
        const r = await fetch('/api/status');
        if (!r.ok) return;
        const data = await r.json();
        const agents = data.agents || [];
        if (agents.length === 0) {
            document.getElementById('fleet-table').innerHTML = '<div class="empty">No agents connected</div>';
            return;
        }

        const configVersion = configData?.configVersion || null;
        // Build segment→agents map from config topology
        const segmentMap = {}; // segmentId → agentId[]
        const agentSegment = {}; // agentId → segmentId
        if (configData?.topology?.agents) {
            for (const a of configData.topology.agents) {
                const seg = a.segmentId || '__unassigned__';
                if (!segmentMap[seg]) segmentMap[seg] = [];
                segmentMap[seg].push(a.agentId);
                agentSegment[a.agentId] = seg;
            }
        }

        // Build membership lookup: agentId → groupId
        const groupLookup = {};
        if (membershipData?.agents) {
            for (const m of membershipData.agents) {
                groupLookup[m.agentId] = m.groupId;
            }
        }

        const agentById = {};
        for (const a of agents) agentById[a.agentId] = a;

        let html = '<table><thead><tr><th>Agent ID</th><th>Status</th><th>Segment</th><th>Group</th><th>Config Version</th><th>Last Seen</th><th>Bundles</th></tr></thead><tbody>';

        // Determine rendering order: segment-grouped agents first, then unassigned
        const renderedAgents = new Set();
        const segments = Object.keys(segmentMap).filter(s => s !== '__unassigned__').sort();

        for (const seg of segments) {
            html += `<tr class="segment-header"><td colspan="7">Segment: ${seg}</td></tr>`;
            for (const agentId of segmentMap[seg]) {
                const a = agentById[agentId];
                if (!a) continue;
                renderedAgents.add(agentId);
                html += agentRow(a, seg, groupLookup[agentId] || '—', configVersion);
            }
        }

        // Unassigned from topology
        if (segmentMap['__unassigned__']) {
            html += `<tr class="segment-header segment-unassigned"><td colspan="7">Unassigned (topology)</td></tr>`;
            for (const agentId of segmentMap['__unassigned__']) {
                const a = agentById[agentId];
                if (!a) continue;
                renderedAgents.add(agentId);
                html += agentRow(a, '—', groupLookup[agentId] || '—', configVersion);
            }
        }

        // Agents not in topology at all
        for (const a of agents) {
            if (!renderedAgents.has(a.agentId)) {
                html += agentRow(a, '—', groupLookup[a.agentId] || '—', configVersion);
            }
        }

        html += '</tbody></table>';
        document.getElementById('fleet-table').innerHTML = html;
    } catch (e) { console.error('Fleet load error', e); }
}

function agentRow(a, seg, groupId, configVersion) {
    const bundles = Object.entries(a.bundles || {}).map(([id, s]) => `${id}: ${s.state}`).join(', ') || '—';
    const appliedVer = a.appliedConfigVersion || null;
    const stale = configVersion && appliedVer && appliedVer !== configVersion;
    const configCell = appliedVer
        ? `${appliedVer.substring(0, 20)}${stale ? ' <span class="config-stale">(stale)</span>' : ''}`
        : '—';
    return `<tr><td>${a.agentId}</td><td>${badge(a.presence)}</td><td>${seg}</td><td>${groupId}</td><td>${configCell}</td><td>${new Date(a.lastSeenAt).toLocaleTimeString()}</td><td>${bundles}</td></tr>`;
}

async function loadGroups() {
    try {
        const r = await fetch('/api/groups');
        if (!r.ok) return;
        const data = await r.json();
        const groups = data.groups || [];
        if (groups.length === 0) {
            document.getElementById('groups-table').innerHTML = '<div class="empty">No groups defined</div>';
            return;
        }
        let html = '<table><thead><tr><th>Group ID</th><th>Members</th></tr></thead><tbody>';
        for (const g of groups) {
            const members = (g.members || []).map(m => m.agentId).join(', ') || '—';
            html += `<tr><td>${g.groupId}</td><td>${members}</td></tr>`;
        }
        html += '</tbody></table>';
        document.getElementById('groups-table').innerHTML = html;
    } catch (e) { console.error('Groups load error', e); }
}

async function loadIntents() {
    try {
        const r = await fetch('/api/intents?limit=50');
        if (!r.ok) return;
        const data = await r.json();
        const items = data.items || [];
        if (items.length === 0) {
            document.getElementById('intents-table').innerHTML = '<div class="empty">No intents</div>';
            return;
        }
        let html = '<table><thead><tr><th>Intent ID</th><th>Agent</th><th>Bundle</th><th>Version</th><th>State</th><th>Created</th></tr></thead><tbody>';
        for (const i of items) {
            html += `<tr><td>${i.intentId}</td><td>${i.agentId}</td><td>${i.bundleId}</td><td>${i.version}</td><td>${badge(i.state)}</td><td>${new Date(i.createdAt).toLocaleString()}</td></tr>`;
        }
        html += '</tbody></table>';
        document.getElementById('intents-table').innerHTML = html;
    } catch (e) { console.error('Intents load error', e); }
}

async function loadMessages() {
    try {
        const r = await fetch('/api/messages');
        if (!r.ok) return;
        const data = await r.json();
        const items = data.items || [];
        if (items.length === 0) {
            document.getElementById('messages-table').innerHTML = '<div class="empty">No messages</div>';
            return;
        }
        let html = '<table><thead><tr><th>Severity</th><th>Title</th><th>Detail</th><th>At</th></tr></thead><tbody>';
        for (const m of items) {
            html += `<tr><td>${badge(m.severity)}</td><td>${m.title}</td><td>${m.detail}</td><td>${new Date(m.createdAt).toLocaleString()}</td></tr>`;
        }
        html += '</tbody></table>';
        document.getElementById('messages-table').innerHTML = html;
    } catch (e) { console.error('Messages load error', e); }
}

async function refresh() {
    document.getElementById('status').textContent = `Last refresh: ${new Date().toLocaleTimeString()}`;

    // Parallel fetches for all data
    const [configResp, membershipResp] = await Promise.allSettled([
        fetch('/api/config').then(r => r.ok ? r.json() : null).catch(() => null),
        fetch('/api/membership/agents').then(r => r.ok ? r.json() : null).catch(() => null),
    ]);

    const configData = configResp.status === 'fulfilled' ? configResp.value : null;
    const membershipData = membershipResp.status === 'fulfilled' ? membershipResp.value : null;

    // Config version banner
    const banner = document.getElementById('config-banner');
    if (configData?.configVersion) {
        banner.style.display = 'block';
        banner.textContent = `Site config v${configData.configVersion.substring(0, 24)} — ${configData.agentCount ?? 0} agents, ${configData.segmentCount ?? 0} segments`;
    } else {
        banner.style.display = 'none';
    }

    await Promise.all([
        loadFleet(configData, membershipData),
        loadGroups(),
        loadIntents(),
        loadMessages(),
    ]);
}

refresh();
setInterval(refresh, REFRESH_MS);
