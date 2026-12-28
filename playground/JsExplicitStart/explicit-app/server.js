const http = require('http');
const port = process.env.PORT || 3000;
http.createServer((_, res) => res.end('Hello from explicit-app\n')).listen(port, () => console.log('explicit-app listening on ' + port));
