/**
 * ErrorPage Component
 *
 * Shown for an unknown address and for an error thrown while a page renders.
 * Without it React Router shows its own error page, which is written for developers.
 */

import { Link, isRouteErrorResponse, useRouteError } from 'react-router-dom';

export function ErrorPage() {
  const error = useRouteError();
  const notFound = isRouteErrorResponse(error) && error.status === 404;

  return (
    <div className="min-h-screen bg-gray-50 flex flex-col items-center justify-center px-4 text-center">
      <h1 className="text-3xl font-extrabold text-gray-900">
        {notFound ? 'Page not found' : 'Something went wrong'}
      </h1>
      <p className="mt-2 text-gray-600">
        {notFound ? "This address doesn't exist." : 'The page could not be shown. Try opening it again.'}
      </p>
      <Link to="/" className="mt-6 font-medium text-[#4a6ba8] hover:text-[#3d5789]">
        Go to the start page
      </Link>
    </div>
  );
}
