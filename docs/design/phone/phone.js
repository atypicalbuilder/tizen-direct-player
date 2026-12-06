// Phone mocks: extra icons on top of ../mock.js, and the status/gesture bar insets the viewer app passes in the URL
// (?top=<dp>&bottom=<dp>&fs=<font scale>), so the page lines up with the real system bars on the emulator or phone.
(function () {
  var q = new URLSearchParams(location.search), root = document.documentElement.style;
  if (q.get('top')) root.setProperty('--top', q.get('top') + 'px');
  if (q.get('bottom')) root.setProperty('--bottom', q.get('bottom') + 'px');
  if (q.get('fs')) root.setProperty('--fs', q.get('fs'));
  var P = {
    mic: '<path d="M12 14.5a3.5 3.5 0 0 0 3.5-3.5V5.5a3.5 3.5 0 1 0-7 0V11a3.5 3.5 0 0 0 3.5 3.5z"/><path d="M18.3 10.6a1 1 0 0 0-2 .1A4.3 4.3 0 0 1 12 15.3a4.3 4.3 0 0 1-4.3-4.6 1 1 0 0 0-2-.1 6.3 6.3 0 0 0 5.3 6.6V20H8.7a1 1 0 0 0 0 2h6.6a1 1 0 0 0 0-2H13v-2.8a6.3 6.3 0 0 0 5.3-6.6z"/>',
    search: '<path d="M10.5 3a7.5 7.5 0 0 1 6 12l4.3 4.3a1.2 1.2 0 0 1-1.7 1.7l-4.3-4.3A7.5 7.5 0 1 1 10.5 3zm0 2.4a5.1 5.1 0 1 0 0 10.2 5.1 5.1 0 0 0 0-10.2z"/>',
    home: '<path d="M11.2 3.3a1.3 1.3 0 0 1 1.6 0l8 6.3c.3.2.5.6.5 1V20a1.5 1.5 0 0 1-1.5 1.5h-4.6V15a1 1 0 0 0-1-1h-4.4a1 1 0 0 0-1 1v6.5H4.2A1.5 1.5 0 0 1 2.7 20v-9.4c0-.4.2-.8.5-1z"/>',
    list: '<path d="M5 4.5h11.5A2.5 2.5 0 0 1 19 7v14.2a.6.6 0 0 1-1 .5l-6.7-4.6-6.7 4.6a.6.6 0 0 1-.9-.5V5.8A1.3 1.3 0 0 1 5 4.5z"/>',
    tv: '<path d="M4 4.5h16A2.5 2.5 0 0 1 22.5 7v9.5A2.5 2.5 0 0 1 20 19H4a2.5 2.5 0 0 1-2.5-2.5V7A2.5 2.5 0 0 1 4 4.5zm0 2.2a.4.4 0 0 0-.3.3v9.5c0 .2.1.3.3.3h16c.2 0 .3-.1.3-.3V7a.4.4 0 0 0-.3-.3z"/><rect x="7" y="20" width="10" height="2" rx="1"/>',
    power: '<path d="M13.2 3a1.2 1.2 0 0 0-2.4 0v8a1.2 1.2 0 0 0 2.4 0z"/><path d="M7.4 6.3a1.2 1.2 0 0 0-1.6-1.8 9 9 0 1 0 12.4 0 1.2 1.2 0 1 0-1.6 1.8 6.6 6.6 0 1 1-9.2 0z"/>',
    back: '<path d="M10.6 5.3a1.2 1.2 0 0 1 0 1.7L6.8 10.8H20a1.2 1.2 0 0 1 0 2.4H6.8l3.8 3.8a1.2 1.2 0 0 1-1.7 1.7l-5.9-5.9a1.2 1.2 0 0 1 0-1.6l5.9-5.9a1.2 1.2 0 0 1 1.7 0z"/>',
    close: '<path d="M6.3 4.6 12 10.3l5.7-5.7a1.2 1.2 0 0 1 1.7 1.7L13.7 12l5.7 5.7a1.2 1.2 0 0 1-1.7 1.7L12 13.7l-5.7 5.7a1.2 1.2 0 0 1-1.7-1.7l5.7-5.7-5.7-5.7a1.2 1.2 0 0 1 1.7-1.7z"/>',
    back10: '<path d="M12 4.2V2.1a.5.5 0 0 0-.8-.4L7.3 4.6a.5.5 0 0 0 0 .8l3.9 2.9a.5.5 0 0 0 .8-.4V6.2a6.8 6.8 0 1 1-6.8 6.8 1 1 0 0 0-2 0A8.8 8.8 0 1 0 12 4.2z"/><text x="12" y="16.3" font-size="7.5" font-weight="800" text-anchor="middle" font-family="Helvetica, Arial">10</text>',
    fwd10: '<path d="M12 4.2V2.1a.5.5 0 0 1 .8-.4l3.9 2.9a.5.5 0 0 1 0 .8l-3.9 2.9a.5.5 0 0 1-.8-.4V6.2a6.8 6.8 0 1 0 6.8 6.8 1 1 0 0 1 2 0A8.8 8.8 0 1 1 12 4.2z"/><text x="12" y="16.3" font-size="7.5" font-weight="800" text-anchor="middle" font-family="Helvetica, Arial">10</text>',
    volup: '<path d="M3 9.5v5a1 1 0 0 0 1 1h3.2l4.6 3.8a.7.7 0 0 0 1.2-.6V5.3a.7.7 0 0 0-1.2-.6L7.2 8.5H4a1 1 0 0 0-1 1z"/><rect x="16" y="11" width="6" height="2" rx="1"/><rect x="18" y="9" width="2" height="6" rx="1"/>',
    voldown: '<path d="M3 9.5v5a1 1 0 0 0 1 1h3.2l4.6 3.8a.7.7 0 0 0 1.2-.6V5.3a.7.7 0 0 0-1.2-.6L7.2 8.5H4a1 1 0 0 0-1 1z"/><rect x="16" y="11" width="6" height="2" rx="1"/>',
    spark: '<path d="M12 2.5c.4 0 .7.3.8.6l1.2 4.1a4 4 0 0 0 2.8 2.8l4.1 1.2a.8.8 0 0 1 0 1.6l-4.1 1.2a4 4 0 0 0-2.8 2.8L12.8 21a.8.8 0 0 1-1.6 0L10 16.8a4 4 0 0 0-2.8-2.8l-4.1-1.2a.8.8 0 0 1 0-1.6L7.2 10A4 4 0 0 0 10 7.2l1.2-4.1c.1-.3.4-.6.8-.6z"/>',
  };
  var s = '<svg xmlns="http://www.w3.org/2000/svg" style="position:absolute;width:0;height:0;overflow:hidden">';
  for (var k in P) s += '<symbol id="i-' + k + '" viewBox="0 0 24 24">' + P[k] + '</symbol>';
  document.body.insertAdjacentHTML('afterbegin', s + '</svg>');
})();
