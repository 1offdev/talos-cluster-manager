// Full-page destinations start a new circuit. Keep only the reading position in this tab.
const positionKey = "tcm.ask.position";

function remember(event) {
    if (!event.target.closest("a.ask-open[data-enhance-nav]") ||
        event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    try {
        sessionStorage.setItem(positionKey, JSON.stringify([Date.now(), event.currentTarget.scrollTop]));
    } catch { /* Session storage is optional. */ }
}

export function latest(feed) {
    if (!feed) return;
    feed.addEventListener("click", remember);
    try {
        const saved = sessionStorage.getItem(positionKey);
        sessionStorage.removeItem(positionKey);
        if (saved) {
            const [time, offset] = JSON.parse(saved);
            if (Date.now() - time < 15000 && Number.isFinite(offset)) {
                feed.scrollTop = offset;
                return;
            }
        }
    } catch { /* Fall back to the latest message. */ }
    feed.scrollTop = feed.scrollHeight;
}
