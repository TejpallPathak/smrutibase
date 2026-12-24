// A helper module for the handlers (require.pb.js).
const a = require("./cycle_a.js")

module.exports = {
  greet: (who) => "hi " + who,
  fromNodeModules: () => require("mypkg").hello(),
  cycle: () => a.describe(),
  filename: __filename,
  dirname: __dirname,
}
