// The route map (Messages/Route, Contacts/Route): numbered markers from the sender through the repeaters to this
// radio, joined by lines. A line is dashed when either end is a best guess, and dotted across a gap (an
// unknown repeater, or one with no location). The steps come from a data attribute, since the CSP allows no inline script.
(function () {
    'use strict';

    var el = document.getElementById('route-map');
    if (!el || !window.L) { return; }

    var steps = [];
    try { steps = JSON.parse(el.dataset.steps || '[]'); } catch (e) { steps = []; }

    var map = L.map(el, { worldCopyJump: true });
    L.tileLayer(el.dataset.tiles, {
        maxZoom: 19,
        attribution: el.dataset.attribution,
        // The site sends no referrer by default; the OpenStreetMap tile servers want to know which site is asking.
        referrerPolicy: 'strict-origin-when-cross-origin',
    }).addTo(map);

    var styles = getComputedStyle(document.documentElement);
    var colour = (styles.getPropertyValue('--bs-primary') || '#0d6efd').trim();

    function placed(s) { return s && s.lat != null && s.lon != null; }

    function marker(s) {
        var label = s.kind === 'sender' ? '<i class="bi bi-person"></i>' : s.kind === 'self' ? '<i class="bi bi-broadcast-pin"></i>' : String(s.number);
        var icon = L.divIcon({
            className: '',
            html: '<span class="app-route-badge ' + s.kind.toLowerCase() + '">' + label + '</span>',
            iconSize: [26, 26],
            iconAnchor: [13, 13],
        });
        var m = L.marker([s.lat, s.lon], { icon: icon, keyboard: true, title: s.name }).addTo(map);
        var box = document.createElement('div');
        var name = document.createElement(s.url ? 'a' : 'span');
        if (s.url) { name.href = s.url; }
        name.className = 'fw-semibold';
        name.textContent = s.name;
        box.appendChild(name);
        var info = document.createElement('div');
        info.className = 'small text-body-secondary';
        info.textContent = s.kind === 'sender' ? 'Sender' : s.kind === 'self' ? 'This radio'
            : 'Hop ' + s.number + (s.kind === 'Probable' ? ' (best guess)' : '');
        box.appendChild(info);
        m.bindPopup(box);
    }

    // Each line runs from the last place on the map, like the distances in the list. Across a gap (an unknown
    // repeater, or one with no location, in between) it's a dotted line.
    var bounds = [];
    var last = null;
    steps.forEach(function (s, i) {
        if (!placed(s)) { return; }
        marker(s);
        bounds.push([s.lat, s.lon]);
        if (last && el.dataset.lines !== 'false') {
            var gap = steps[i - 1] !== last;
            var guess = s.kind === 'Probable' || last.kind === 'Probable';
            L.polyline([[last.lat, last.lon], [s.lat, s.lon]], gap
                ? { color: '#343a40', weight: 4, opacity: 0.8, dashArray: '1 9', lineCap: 'round' }
                : { color: colour, weight: 3, opacity: 0.85, dashArray: guess ? '6 8' : null }).addTo(map);
        }
        last = s;
    });

    if (bounds.length === 1) {
        map.setView(bounds[0], 12);
    } else if (bounds.length > 1) {
        map.fitBounds(bounds, { padding: [30, 30], maxZoom: 15 });
    }
})();
