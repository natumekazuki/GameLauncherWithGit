const readers = new WeakMap();
const diagrams = new WeakMap();

export function openReader(dialog, receiver) {
    dialog.addEventListener("cancel", event => {
        event.preventDefault();
        receiver.invokeMethodAsync("CloseAsync").catch(() => {});
    }, { once: true });
    dialog.showModal();
}

export function closeReader(dialog, scroller) {
    if (scroller) readers.get(scroller)?.disconnect();
    if (dialog?.open) dialog.close();
}

export function observeEnd(scroller, end, receiver) {
    if (!scroller || !end) return;
    readers.get(scroller)?.disconnect();
    const observer = new IntersectionObserver(entries => {
        if (!entries.some(entry => entry.isIntersecting)) return;
        observer.disconnect();
        receiver.invokeMethodAsync("ReadNextAsync").catch(() => {});
    }, { root: scroller, rootMargin: "0px 0px 160px" });
    readers.set(scroller, observer);
    observer.observe(end);
}

export function returnToText(anchor) {
    const button = document.getElementById(anchor);
    button?.scrollIntoView({ block: "nearest" });
    button?.focus({ preventScroll: true });
}

export function observeDiagram(root, receiver) {
    const controller = new AbortController();
    const options = { signal: controller.signal };
    diagrams.set(root, controller);
    let gesture, suppressClick = false;
    const triggerAt = target => target instanceof Element
        ? target.closest("button[data-flow-link-id]:not(:disabled), button[data-flow-node-id]") : null;

    function draw(x, y) {
        const button = gesture.button;
        const svg = button.closest("svg");
        const line = svg.querySelector("[data-flow-drag-line]");
        const matrix = svg.getScreenCTM();
        if (!line || !matrix) return;
        const bounds = button.getBoundingClientRect();
        const point = (x, y) => new DOMPoint(x, y).matrixTransform(matrix.inverse());
        const from = point(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2);
        const to = point(x, y);
        for (const [name, value] of Object.entries({ x1: from.x, y1: from.y, x2: to.x, y2: to.y }))
            line.setAttribute(name, value);
        root.classList.add("flow-dragging");
    }

    function finish(x, y, drop) {
        if (!gesture) return;
        const { button, fromId, state, hold } = gesture;
        gesture = null;
        clearTimeout(hold);
        root.classList.remove("flow-dragging");
        button.classList.remove("flow-node-drag");
        if (state === "press") return;
        suppressClick = true;
        if (!drop || state !== "connect" || !root.hasAttribute("data-flow-drag-enabled") || !root.contains(button)) return;
        const hit = document.elementFromPoint(x, y)?.closest(".flow-node-frame");
        const target = hit?.querySelector("button[data-flow-node-id]");
        if (target && root.contains(target) && target.dataset.flowNodeId !== fromId)
            receiver.invokeMethodAsync("ConnectNodesAsync", fromId, target.dataset.flowNodeId).catch(() => {});
    }

    root.addEventListener("pointerdown", event => {
        if (event.button !== 0 || !event.isPrimary || gesture) return;
        suppressClick = false;
        if (!root.hasAttribute("data-flow-drag-enabled")) return;
        const button = triggerAt(event.target);
        if (!button) return;
        const fromNode = button.dataset.flowNodeId;
        gesture = {
            button, fromId: fromNode ?? button.dataset.flowLinkId,
            x: event.clientX, y: event.clientY, pointer: event.pointerId, state: "press",
            viewport: fromNode && event.pointerType === "touch" ? button.closest(".flow-viewport") : null
        };
        if (fromNode) gesture.hold = setTimeout(() => {
            gesture.state = "connect";
            button.classList.add("flow-node-drag");
        }, 500);
    }, options);
    window.addEventListener("pointermove", event => {
        if (!gesture || gesture.pointer !== event.pointerId) return;
        const { x, y, button, hold, viewport } = gesture;
        if (gesture.state === "press") {
            if (Math.hypot(event.clientX - x, event.clientY - y) < 6) return;
            clearTimeout(hold);
            gesture.state = hold === undefined ? "connect" : "move";
            if (gesture.state === "connect") button.classList.add("flow-node-drag");
        }
        if (gesture.state === "connect") draw(event.clientX, event.clientY);
        else if (viewport) {
            viewport.scrollBy(x - event.clientX, y - event.clientY);
            gesture.x = event.clientX;
            gesture.y = event.clientY;
        }
    }, options);
    window.addEventListener("pointerup", event => {
        if (gesture?.pointer === event.pointerId) finish(event.clientX, event.clientY, true);
    }, options);
    window.addEventListener("pointercancel", event => {
        if (gesture?.pointer === event.pointerId) finish(0, 0, false);
    }, options);
    window.addEventListener("blur", () => finish(0, 0, false), options);
    controller.signal.addEventListener("abort", () => finish(0, 0, false), { once: true });
    root.addEventListener("contextmenu", event => {
        if (gesture?.hold !== undefined) event.preventDefault();
    }, options);

    root.addEventListener("click", event => {
        if (!suppressClick || event.detail === 0) return;
        suppressClick = false;
        event.preventDefault();
        event.stopImmediatePropagation();
    }, { ...options, capture: true });
    root.addEventListener("keydown", event => {
        if (event.key === " " && event.target.closest(".flow-edge-action")) event.preventDefault();
    }, options);
}

export function revealNode(viewport, id) {
    const node = viewport.querySelector(`[data-flow-node-id="${CSS.escape(id)}"]`);
    if (!node) return;
    const bounds = viewport.getBoundingClientRect();
    const box = node.getBoundingClientRect();
    if (box.top < bounds.top || box.bottom > bounds.bottom)
        viewport.scrollTop += box.top - bounds.top - (bounds.height - box.height) / 2;
    if (box.left < bounds.left || box.right > bounds.right)
        viewport.scrollLeft += box.left - bounds.left - (bounds.width - box.width) / 2;
}

export function unobserveDiagram(root) {
    diagrams.get(root)?.abort();
    diagrams.delete(root);
}
