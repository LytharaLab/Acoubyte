"use strict";

const byId = (id) => document.getElementById(id);
const lineTabs = byId("lines");
const drafts = new Map();
const formatCount = new Intl.NumberFormat("zh-CN");
let config;
let lines = [];
let selectedId;
let editors = [];
let endpoints = [];
let pendingSaves = 0;
let revision = 0;

function element(tag, className, content) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (content !== undefined) node.textContent = content;
    return node;
}

async function request(path, options) {
    const response = await fetch(path, { ...options, signal: AbortSignal.timeout(5000) });
    if (!response.ok) {
        const failure = await response.json().catch(() => null);
        throw new Error(failure?.error ?? `HTTP ${response.status}`);
    }
    return response.json();
}

function makeEndpoint(name) {
    const card = element("div", "endpoint");
    const heading = element("div", "endpoint-heading");
    const state = element("span", "state");
    heading.append(element("h3", "", `端点 ${name}`), state);
    const row = element("div", "endpoint-address");
    const address = element("input");
    address.readOnly = true;
    address.spellcheck = false;
    address.setAttribute("aria-label", `端点 ${name} 的 PCM 地址`);
    const copy = element("button", "", "复制地址");
    copy.addEventListener("click", async () => {
        try {
            await navigator.clipboard.writeText(address.value);
            copy.textContent = "已复制";
            setTimeout(() => { copy.textContent = "复制地址"; }, 1300);
        } catch {
            address.focus();
            address.select();
        }
    });
    row.append(address, copy);
    card.append(heading, row);
    return { card, state, address };
}

function meterRow(name, target) {
    const label = element("span", "", name);
    const meter = element("meter");
    meter.min = -65;
    meter.max = 0;
    meter.value = -65;
    meter.setAttribute("aria-label", name);
    const value = element("output", "", "—");
    target.append(label, meter, value);
    return { meter, value };
}

function drawEditor(lineId, direction, title, snapshot) {
    const key = `${lineId}/${direction}`;
    const form = element("form", "direction");
    const heading = element("div", "direction-heading");
    const state = element("span", "state");
    heading.append(element("h3", "", title), state);
    const meters = element("div", "meters");
    const input = meterRow("输入", meters);
    const output = meterRow("输出", meters);
    const stats = element("p", "stats");
    const controls = element("div", "controls");
    const preset = element("select");
    preset.setAttribute("aria-label", `${title} 干扰预设`);
    preset.append(new Option("载入预设…", ""));
    config.presets.forEach((item, index) => preset.append(new Option(item.name, String(index))));
    const apply = element("button", "primary", "应用干扰");
    apply.type = "submit";
    const restore = element("button", "", "撤销编辑");
    restore.type = "button";
    controls.append(preset, apply, restore);
    const feedback = element("p", "feedback");
    feedback.setAttribute("role", "status");
    form.append(heading, meters, stats, controls);

    const groups = new Map();
    const fields = new Map();
    for (const field of config.fields) {
        if (!groups.has(field.group)) {
            const details = element("details");
            details.open = field.group === "电平";
            const group = element("div", "fields");
            details.append(element("summary", "", field.group), group);
            groups.set(field.group, group);
            form.append(details);
        }
        const label = element("label", field.toggle ? "field toggle" : "field");
        const control = element("input");
        control.type = field.toggle ? "checkbox" : "number";
        if (field.toggle) {
            label.append(control, element("span", "", field.label));
        } else {
            control.min = field.min;
            control.max = field.max;
            control.step = field.step;
            control.required = true;
            const number = element("span", "number");
            number.append(control, element("span", "unit", field.unit));
            label.append(element("span", "", field.label), number);
        }
        fields.set(field.key, control);
        groups.get(field.group).append(label);
    }
    form.append(feedback);

    function fill(values) {
        for (const field of config.fields) {
            const control = fields.get(field.key);
            const value = values[field.key] ?? field.default;
            if (field.toggle) control.checked = Boolean(value);
            else control.value = value;
        }
    }

    function values() {
        return Object.fromEntries(config.fields.map((field) => {
            const control = fields.get(field.key);
            return [field.key, field.toggle ? Number(control.checked) : control.value];
        }));
    }

    const draft = () => {
        drafts.set(key, values());
        feedback.textContent = "有未应用的修改";
        feedback.classList.remove("error");
    };
    let latest = snapshot;
    fill(drafts.get(key) ?? latest.settings);
    if (drafts.has(key)) feedback.textContent = "有未应用的修改";

    form.addEventListener("input", (event) => { if (event.target !== preset) draft(); });
    form.addEventListener("invalid", (event) => {
        const group = event.target.closest("details");
        if (group) group.open = true;
    }, true);
    preset.addEventListener("change", () => {
        if (preset.value === "") return;
        fill(config.presets[Number(preset.value)].values);
        preset.value = "";
        draft();
    });
    restore.addEventListener("click", () => {
        drafts.delete(key);
        fill(latest.settings);
        feedback.textContent = "已恢复当前线路设置";
        feedback.classList.remove("error");
    });
    form.addEventListener("submit", async (event) => {
        event.preventDefault();
        pendingSaves++;
        revision++;
        for (const tab of lineTabs.children) tab.disabled = true;
        const data = Object.fromEntries(Object.entries(values()).map(([name, value]) => [name, Number(value)]));
        for (const control of form.elements) control.disabled = true;
        feedback.classList.remove("error");
        try {
            const updated = await request(`/api/lines/${key}`, {
                method: "PUT",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify(data)
            });
            const line = lines.find((item) => item.id === lineId);
            line[direction === "a-to-b" ? "aToB" : "bToA"] = updated;
            drafts.delete(key);
            refreshEditor(updated);
            feedback.textContent = "已应用到正在运行的线路";
        } catch (error) {
            feedback.textContent = error.message;
            feedback.classList.add("error");
        } finally {
            for (const control of form.elements) control.disabled = false;
            pendingSaves--;
            if (!pendingSaves) {
                for (const tab of lineTabs.children) tab.disabled = false;
            }
        }
    });

    function refreshEditor(next) {
        const changed = config.fields.some((field) => latest.settings[field.key] !== next.settings[field.key]);
        latest = next;
        if (changed && !drafts.has(key)) fill(next.settings);
        state.textContent = next.clean ? "直通" : next.settings.mute ? "静音" : "干扰已启用";
        state.classList.toggle("online", next.clean);
        updateMeter(input, next.inputRms);
        updateMeter(output, next.outputRms);
        const count = (name) => formatCount.format(next[name]);
        stats.textContent = `收 ${count("received")} · 发 ${count("forwarded")} · 丢块 ${count("dropped")} · 削波采样 ${count("clipped")} · 等待采样 ${count("underruns")} · 发送溢出 ${count("overflows")}`;
    }

    refreshEditor(snapshot);
    return { form, refresh: refreshEditor };
}

function updateMeter(display, rms) {
    const db = rms > 0 ? 20 * Math.log10(rms) : -Infinity;
    display.meter.value = Math.max(-65, db);
    display.value.textContent = Number.isFinite(db) ? `${db.toFixed(1)} dBFS` : "— dBFS";
}

function showLine(id) {
    selectedId = id;
    const line = lines.find((item) => item.id === id);
    for (const tab of lineTabs.children) {
        tab.setAttribute("aria-pressed", String(Number(tab.dataset.id) === id));
    }
    byId("selected").hidden = false;
    byId("line-title").textContent = `线路 ${id}`;
    endpoints = [makeEndpoint("A"), makeEndpoint("B")];
    byId("endpoints").replaceChildren(...endpoints.map((item) => item.card));
    editors = [drawEditor(id, "a-to-b", "A → B", line.aToB), drawEditor(id, "b-to-a", "B → A", line.bToA)];
    byId("directions").replaceChildren(...editors.map((item) => item.form));
    refreshLine();
}

function refreshLine() {
    const line = lines.find((item) => item.id === selectedId);
    for (const [index, data] of [line.a, line.b].entries()) {
        const endpoint = endpoints[index];
        endpoint.address.value = data.url;
        endpoint.state.textContent = data.connected ? "已接入" : "等待接入";
        endpoint.state.classList.toggle("online", data.connected);
    }
    editors[0].refresh(line.aToB);
    editors[1].refresh(line.bToA);
}

async function poll() {
    const status = byId("status");
    const problem = byId("problem");
    try {
        config ??= await request("/api/config");
        const startRevision = revision;
        const next = await request("/api/lines");
        if (!pendingSaves && startRevision === revision) {
            lines = next;
            if (selectedId === undefined) {
                byId("format").textContent = `PCM ${formatCount.format(config.sampleRate)} Hz · 单声道 Float32 · ${config.frameMilliseconds} ms/块 · 监听 ${config.pcmBind}`;
                for (const line of lines) {
                    const tab = element("button", "", `线路 ${line.id}`);
                    tab.dataset.id = line.id;
                    tab.id = `line-${line.id}`;
                    tab.setAttribute("aria-controls", "selected");
                    tab.addEventListener("click", () => showLine(line.id));
                    lineTabs.append(tab);
                }
                showLine(lines[0].id);
            } else {
                refreshLine();
            }
        }
        status.textContent = "音线桥在线";
        status.className = "status online";
        problem.hidden = true;
    } catch (error) {
        status.textContent = "音线桥不可达";
        status.className = "status offline";
        problem.textContent = `获取线路状态失败。正在重试。 ${error.message}`;
        problem.hidden = false;
    } finally {
        setTimeout(poll, 750);
    }
}

poll();
