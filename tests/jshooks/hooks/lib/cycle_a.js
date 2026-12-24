// a requires b, which requires a back while a is still loading: b sees a's exports as they are at that moment.
exports.early = "a-early"
const b = require("./cycle_b.js")
exports.late = "a-late"
exports.describe = () => b.seenFromB + " / " + exports.late
