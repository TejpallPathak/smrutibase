const a = require("./cycle_a.js")
exports.seenFromB = "b saw " + JSON.stringify(Object.keys(a)) + " " + a.early
