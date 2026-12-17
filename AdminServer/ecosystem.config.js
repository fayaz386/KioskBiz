module.exports = {
    apps: [
        {
            name: 'kioskbiz-portal',
            script: './server.js',
            cwd: __dirname,
            env: {
                PORT: 5055,
                HOST: '0.0.0.0'
            }
        }
    ]
};
