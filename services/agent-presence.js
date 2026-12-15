// When a paired computer counts as ONLINE (ROADMAP AG-2b). Its own module so agents.js and
// commands.js can both read it without requiring each other (Architect, PR #38): agents.js
// needs commands.js for the heartbeat's delivery, commands.js needs only this number.
//
// Seen within this long counts as online. The agent beats every 30 s, so 90 s tolerates
// two lost beats. The web app greys out restore past it, and the server re-checks it
// when a command is created (AG-2b-3) -- the button is never the only control.
const ONLINE_WINDOW_MS = 90 * 1000;

module.exports = { ONLINE_WINDOW_MS };
