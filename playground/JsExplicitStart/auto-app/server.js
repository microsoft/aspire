const http = require('http');
const port = process.env.PORT || 3000;
http.createServer((_, res) => res.end('Hello from auto-app\n')).listen(port, () => console.log('auto-app listening on ' + port));
