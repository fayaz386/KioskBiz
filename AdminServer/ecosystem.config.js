module.exports = {
    apps: [
        {
            name: 'kioskbiz-portal',
            script: './server.js',
            cwd: __dirname,
            env: {
                PORT: 5060,
                HOST: '0.0.0.0'
            }
        }
    ]
};
