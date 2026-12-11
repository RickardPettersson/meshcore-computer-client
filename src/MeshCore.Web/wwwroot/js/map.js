// The contact map (Contacts/Map): Leaflet with free OpenStreetMap tiles. The points come from data attributes,
// since the CSP allows no inline script. Markers are circles (SVG), coloured by node type to match the key below.
(function () {
    'use strict';

    var el = document.getElementById('contact-map');
    if (!el || !window.L) { return; }

    var points = [];
    try { points = JSON.parse(el.dataset.points || '[]'); } catch (e) { points = []; }

    var colours = {
        Chat: '#0d6efd',
        Repeater: '#fd7e14',
        Room: '#6f42c1',
        Sensor: '#20c997',
        self: '#dc3545',
    };
    var labels = { Chat: 'Companion', Repeater: 'Repeater', Room: 'Room server', Sensor: 'Sensor' };

    var map = L.map(el, { worldCopyJump: true });
    L.tileLayer(el.dataset.tiles, {
        maxZoom: 19,
        attribution: el.dataset.attribution,
        // The site sends no referrer by default; the OpenStreetMap tile servers want to know which site is asking.
        referrerPolicy: 'strict-origin-when-cross-origin',
    }).addTo(map);

    function popup(p) {
        var box = document.createElement('div');
        var name = document.createElement('a');
        name.href = p.url;
        name.className = 'fw-semibold';
        name.textContent = p.name;
        box.appendChild(name);
        var info = document.createElement('div');
        info.className = 'small text-body-secondary';
        info.textContent = p.self ? 'This radio' : (labels[p.type] || p.type);
        if (p.heard) {
            var at = new Date(p.heard);
            if (!isNaN(at)) { info.textContent += ' · heard ' + at.toLocaleString(); }
        }
        box.appendChild(info);
        var where = document.createElement('div');
        where.className = 'small text-body-secondary';
        where.textContent = p.lat.toFixed(5) + ', ' + p.lon.toFixed(5);
        box.appendChild(where);
        return box;
    }

    var bounds = [];
    points.forEach(function (p) {
        var colour = p.self ? colours.self : (colours[p.type] || '#6c757d');
        L.circleMarker([p.lat, p.lon], {
            radius: p.self ? 9 : 7,
            color: '#fff',
            weight: 2,
            fillColor: colour,
            fillOpacity: 0.9,
        })
            .bindTooltip(p.name, { direction: 'top', offset: [0, -8] })
            .bindPopup(popup(p))
            .addTo(map);
        bounds.push([p.lat, p.lon]);
    });

    if (bounds.length === 1) {
        map.setView(bounds[0], 13);
    } else if (bounds.length > 1) {
        map.fitBounds(bounds, { padding: [30, 30], maxZoom: 15 });
    } else {
        map.setView([30, 0], 2);
    }
})();
