class ApiError extends Error { constructor(status, message, data) { super(message); this.status = status; this.data = data || {}; } }
class BadRequestError extends ApiError { constructor(message, data) { super(400, message || 'Something went wrong while processing your request.', data); } }
class ForbiddenError extends ApiError { constructor(message, data) { super(403, message || 'You are not allowed to perform this request.', data); } }
