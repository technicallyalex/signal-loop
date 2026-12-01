const ui = Object.fromEntries(
    ["key-preview", "phase", "reading", "status", "toggle", "open", "theme",
        "use-app", "refresh", "output", "input", "mode", "mode-help", "route-source", "route-status", "active-route",
        "update-status", "check-updates", "github-access", "browse-update", "install-update", "update-companion"]
        .map(id => [id, document.getElementById(id)])
);
const phases = {
    ready: "Ready", setup: "Setup needed", listening: "Listening", live: "Live",
    "no-signal": "No signal", stopping: "Stopping", error: "Check setup"
};
const fallbackRoute = { output: "", input: "", mode: "standard" };
const deviceControls = ["output", "input", "mode", "use-app", "refresh"];
let socket;

function selectDevices(select, devices, selected, placeholder) {
    select.replaceChildren(new Option(placeholder, ""));
    for (const { id, name } of devices) select.add(new Option(name, id));
    if (selected && !devices.some(device => device.id === selected))
        select.add(new Option("Saved device is missing", selected));
    select.value = selected || "";
    select.title = select.selectedOptions[0]?.textContent || "";
}

function routeId(route) {
    return JSON.stringify([route.output || "", route.input || "", route.mode || "standard"]);
}

window.connectElgatoStreamDeckSocket = (port, uuid, event, _info, actionInfo) => {
    const { action, context } = JSON.parse(actionInfo);
    socket?.close();
    const connection = new WebSocket("ws://127.0.0.1:" + port);
    socket = connection;
    let source = "app", appRoute = fallbackRoute, keyRoute = fallbackRoute;
    let outputs = [], inputs = [], settingsLoaded = false, hasDesktop = false, state = {};
    let updatePending = false, updateError = "";
    const selectedRoute = () => source === "key" ? keyRoute : appRoute;

    const send = (command, fields = {}) => {
        if (connection.readyState === WebSocket.OPEN) connection.send(JSON.stringify({
            action, context: uuid, event: "sendToPlugin", payload: { command, ...fields }
        }));
    };

    function renderRouting() {
        const { output, input, mode } = selectedRoute();
        selectDevices(ui.output, outputs, output, "Select an output");
        selectDevices(ui.input, inputs, input, "Select a microphone");
        ui.mode.value = mode || "standard";
        ui["mode-help"].textContent = ui.mode.selectedOptions[0]?.dataset.help || "";
        ui["route-source"].textContent = source === "app"
            ? (hasDesktop ? "Using app settings" : "Using shared settings") : "Saved for this key";
        ui["use-app"].hidden = false;
        ui["use-app"].textContent = source === "app" ? "Save to this key"
            : (hasDesktop ? "Use app settings" : "Use shared settings");
    }

    function renderState() {
        const running = Boolean(state.running);
        renderUpdates(running);
        ui.open.hidden = !hasDesktop;
        ui.open.disabled = !hasDesktop;
        const { output, input } = selectedRoute();
        const hasOutput = outputs.some(device => device.id === output);
        const hasInput = inputs.some(device => device.id === input);
        const routeReady = hasOutput && hasInput;
        for (const id of deviceControls) ui[id].disabled = !settingsLoaded || running;
        ui.toggle.disabled = state.phase === "stopping" || (!running && (!settingsLoaded || !routeReady));
        ui.toggle.textContent = running ? "Stop test" : "Start test";
        let phase = state.phase;
        let status = state.status || "Connecting to Stream Deck…";
        if (!running && settingsLoaded && !routeReady && phase !== "error") {
            phase = "setup";
            status = !hasOutput && !hasInput ? "Choose a playback output and a microphone." :
                !hasOutput ? "Choose a playback output." : "Choose a microphone.";
        }
        ui.phase.textContent = phases[phase] || "Connecting";
        if (ui.status.textContent !== status) ui.status.textContent = status;
        const activeRoute = state.activeRoute;
        const activeNote = ui["active-route"];
        const differentRoute = activeRoute && routeId(activeRoute) !== routeId(selectedRoute());
        activeNote.hidden = !differentRoute;
        if (differentRoute) {
            const outputName = outputs.find(device => device.id === activeRoute.output)?.name || "Another output";
            const inputName = inputs.find(device => device.id === activeRoute.input)?.name || "Another microphone";
            const modeName = [...ui.mode.options].find(option => option.value === activeRoute.mode)?.textContent;
            activeNote.textContent = "This test uses " + [outputName, inputName, modeName].filter(Boolean).join(" · ");
        }
    }

    function renderUpdates(running = Boolean(state.running)) {
        const updates = state.updates || {};
        const blocked = connection.readyState !== WebSocket.OPEN || updatePending || updates.busy;
        ui["check-updates"].disabled = Boolean(blocked);
        ui["github-access"].disabled = Boolean(blocked);
        ui["browse-update"].disabled = Boolean(blocked);
        ui["install-update"].hidden = !updates.availableVersion;
        ui["install-update"].disabled = Boolean(blocked || running);
        ui["update-companion"].hidden = !updates.companionAvailable;
        ui["update-companion"].disabled = Boolean(blocked || running);
        const status = updateError || (updatePending ? "Opening update controls…" : updates.status) ||
            "Add GitHub access to check the private release feed.";
        const note = running && updates.companionAvailable && !updates.availableVersion
            ? status + " Stop the test before updating." : status;
        if (ui["update-status"].textContent !== note) ui["update-status"].textContent = note;
    }

    function requestUpdate(command) {
        updatePending = true;
        updateError = "";
        renderUpdates();
        send(command);
    }

    function save() {
        document.body.dataset.theme = ui.theme.value;
        send("configure", { ...keyRoute, theme: ui.theme.value, route: source });
        renderState();
    }

    connection.addEventListener("open", () => {
        connection.send(JSON.stringify({ event, uuid }));
        send("list");
        renderUpdates();
    });
    connection.addEventListener("message", ({ data }) => {
        if (socket !== connection) return;
        const message = JSON.parse(data);
        if (message.event !== "sendToPropertyInspector" ||
            (message.context !== context && message.context !== uuid)) return;
        const payload = message.payload;
        const desktopChanged = typeof payload.hasDesktop === "boolean" && payload.hasDesktop !== hasDesktop;
        if (desktopChanged) hasDesktop = payload.hasDesktop;
        if (payload.kind === "settings") {
            settingsLoaded = true;
            outputs = payload.outputs || [];
            inputs = payload.inputs || [];
            appRoute = payload.appRoute || fallbackRoute;
            keyRoute = { output: payload.output || "", input: payload.input || "", mode: payload.mode || "standard" };
            source = payload.route === "key" ? "key" : "app";
            ui.theme.value = payload.theme || "dark";
            ui.theme.disabled = false;
            document.body.dataset.theme = ui.theme.value;
            const routeStatus = ui["route-status"];
            routeStatus.textContent = payload.deviceError || "";
            routeStatus.hidden = !payload.deviceError;
            renderRouting();
        } else if (payload.kind === "state") {
            state = payload;
            if (payload.updates) updatePending = false;
            if (payload.appRoute && routeId(payload.appRoute) !== routeId(appRoute)) {
                appRoute = payload.appRoute;
                if (settingsLoaded && source === "app") renderRouting();
            } else if (settingsLoaded && desktopChanged) {
                renderRouting();
            }
            if (payload.keyImage && ui["key-preview"].getAttribute("src") !== payload.keyImage)
                ui["key-preview"].src = payload.keyImage;
            ui.reading.textContent = Number.isFinite(payload.milliseconds) ? payload.milliseconds.toFixed(1) : "—";
        } else if (payload.kind === "updates-error") {
            updatePending = false;
            updateError = payload.status;
        }
        renderState();
    });
    connection.addEventListener("close", () => {
        if (socket !== connection) return;
        for (const id of [...deviceControls, "toggle", "open", "theme"]) ui[id].disabled = true;
        ui.phase.textContent = "Disconnected";
        ui.status.textContent = "Open Stream Deck again to reconnect.";
        renderUpdates();
    });
    ui.open.onclick = () => send("open");
    ui.refresh.onclick = () => send("list");
    ui.toggle.onclick = () => send("toggle");
    ui["check-updates"].onclick = () => requestUpdate("updates-check");
    ui["github-access"].onclick = () => requestUpdate("updates-access");
    ui["browse-update"].onclick = () => requestUpdate("updates-browse");
    ui["install-update"].onclick = () => requestUpdate("updates-install");
    ui["update-companion"].onclick = () => requestUpdate("updates-companion");
    ui.theme.onchange = save;
    ui["use-app"].onclick = () => {
        if (source === "app") {
            keyRoute = { ...appRoute };
            source = "key";
        } else {
            source = "app";
        }
        renderRouting();
        save();
    };
    ui.output.onchange = ui.input.onchange = ui.mode.onchange = () => {
        source = "key";
        keyRoute = { output: ui.output.value, input: ui.input.value, mode: ui.mode.value };
        renderRouting();
        save();
    };
};
